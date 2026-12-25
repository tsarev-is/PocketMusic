using System.ComponentModel;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Platform;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Presentation;
using PocketMusic.DesignSystem;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.DesignSystem.Motion;
using PocketMusic.Downloads;
using PocketMusic.Onboarding;
using PocketMusic.Home;
using PocketMusic.Player;
using PocketMusic.Resources;
using PocketMusic.Texts;
using PocketMusic.ViewModels;
using PocketMusic.Views;
using MotionTimes = PocketMusic.DesignSystem.Motion.Motion;

namespace PocketMusic.Shell;

/// <summary>
/// The app shell: the content of the selected tab with the status strips above it, the mini player, the tab bar of constant
/// height, «Сейчас играет» over them, the first-run steps and the data safety screens over everything, sheets and snackbars.
/// </summary>
public sealed class ShellView : UserControl, IShellSurface
{
    /// <summary>
    /// The height of the tab bar without the system inset.
    /// </summary>
    public const double TabBarHeight = 64;

    /// <summary>
    /// The width from which a window outside a phone puts the tabs at its left side.
    /// </summary>
    internal const double WideFrom = 840;

    private const double RailWidth = 72;

    // From this width the tabs and the playlists have their names beside the icons, unless the owner keeps the side narrow.
    private const double SidebarFrom = 1100;
    private const double SidebarWidth = 232;
    private const double SidebarTabHeight = 44;
    private const double QueueWidth = 360;
    private const string NarrowSideKey = "shell.narrow-side";
    private bool _sidebar;
    private bool _narrowSide = Ui.Service<IAppSettings>()?.Get(NarrowSideKey) == "1";
    private Button? _sideToggle;
    private Library.SidebarPlaylists? _sidePlaylists;
    private readonly DockPanel _side = new() { Name = "Sidebar" };
    private readonly SheetHost _queueColumn = new() { Name = "QueueColumn", IsDocked = true, Width = QueueWidth, IsVisible = false };

    private readonly SheetHost _sheets = new() { Name = "Sheets" };

    // The menu of a queue row is a sheet of its own over the queue sheet: the host of the sheets holds one at a time.
    private readonly SheetHost _rowSheets = new() { Name = "RowMenuSheets" };

    private readonly Border _carLayer = new() { IsVisible = false };
    private Control? _carReturnFocus;
    private BottomSheet? _carQuestion;
    private string? _questionId;

    // Snackbars sit above the modal sheet: «Отменить» stays in reach of touch and of the screen reader while a sheet is open.
    private readonly Panel _aboveSheets = new() { Name = "AboveSheets" };
    private readonly Grid _page = new() { Name = "Page", RowDefinitions = new("*,Auto,Auto"), ColumnDefinitions = new("Auto,*,Auto") };
    private readonly DockPanel _content = new() { Name = "ContentArea", ClipToBounds = true };
    private readonly StackPanel _statusSlot = new() { Name = "StatusSlot" };
    private readonly Panel _statusDock = new() { Name = "StatusDock" };
    private readonly Grid _tabHost = new() { Name = "Below" };
    private readonly Border _miniSlot = new() { Name = "MiniSlot" };
    private readonly Border _tabBar = new() { Name = "TabBar" };
    private readonly Grid _tabButtons = new() { Name = "TabButtons", Height = TabBarHeight };
    private readonly Grid _nowPlayingLayer = new() { Name = "NowPlayingLayer", IsVisible = false };
    private readonly Grid _lyricsLayer = new() { Name = "LyricsLayer", IsVisible = false };
    private readonly Dictionary<TabViewModel, Grid> _tabPanels = [];
    private readonly Dictionary<TabViewModel, Button> _tabButtonsById = [];
    private readonly InsetsHost _insets = new();
    private readonly NameScope _names = new();
    private TimeProvider _clock = Ui.Service<TimeProvider>() ?? TimeProvider.System;
    private ShellViewModel? _model;
    private ScanStatusStripView? _scanStatus;
    private ImportStatusStripView? _importStatus;
    private AccessGateView? _gate;
    private Button? _gateSettings;
    private DownloadsButton? _gateDownloads;
    private Grid? _safety;
    private FolderStepView? _folders;
    private MiniPlayerView? _mini;
    private WidePlayerControls? _wideControls;
    private bool _wide;
    private NowPlayingView? _nowPlaying;
    private readonly Canvas _coverLayer = new() { Name = "CoverLayer", IsHitTestVisible = false };
    internal NowPlayingSheet? PlayerSheet { get; private set; }
    private LyricsView? _lyrics;
    private bool _fullScreen;
    private Control? _colored;
    private IDisposable? _lyricsCover;
    private SnackbarHost? _snackbarHost;
    private BottomSheet? _importBottomSheet;
    private int _layerRequest;
    private TopLevel? _topLevel;
    private CancellationTokenSource? _transition;
    private PageTransition? _running;
    private SharedElementTransition? _lyricsFlight;
    private Action? _finishLyrics;

    /// <summary>
    /// Creates the shell; the view model comes as the data context.
    /// </summary>
    public ShellView()
    {
        this.Role(BackgroundProperty, "Bg.Base");

        // The shell pads itself (InsetsHost): Avalonia reads this switch on the main view as well as on the top level, and
        // left on it pads the whole shell, so the backgrounds stop short of the bars and the safe area counts twice.
        TopLevel.SetAutoSafeAreaPadding(this, false);

        // On Android every text that is a control element becomes a stop of its own for TalkBack, and a touch on the title of the
        // mini player focuses the title, not the button. The button already speaks its text in its name: the texts inside it
        // stay in the tree (TalkBack still reads them for a button without a name) but are no longer stops.
        Styles.Add(new Style(x => x.OfType<Button>().Descendant().OfType<TextBlock>())
        {
            Setters = { new Setter(AutomationProperties.AccessibilityViewProperty, AccessibilityView.Raw) },
        });
        NameScope.SetNameScope(this, _names);
        _sheets.Page = _page;

        // The row menu is modal over the sheet of the queue the way a sheet is over the page: the host shows the screen reader
        // only the open menu, and the sheet under it is out of reach of touch.
        _rowSheets.Page = _sheets;
        // The page of the car is plain from edge to edge, behind the bars of the system too.
        _carLayer.Role(BackgroundProperty, "Bg.Base");
        Content = new Grid { Children = { new AmbientBackground(Ui.Ambient), _rowSheets, _carLayer, _aboveSheets, new MusicDrop(this, () => _model) } };
        _rowSheets.Closed += _ => LastQueueRowMenu = null;
        _queueColumn.Closed += _ =>
        {
            _queueColumn.IsVisible = false;
            _wideControls?.ShowQueueOpen(false);
        };
        _insets.Changed += ApplyInsets;
        SizeChanged += (_, _) =>
        {
            ArrangeTabs();
            ApplyInsets();
        };
        _content.AddHandler(GotFocusEvent, (_, _) => BringFocusIntoView(), RoutingStrategies.Bubble);
        _content.AddHandler(ScrollViewer.ScrollChangedEvent, (_, e) => KeepAboveSnackbar(e), RoutingStrategies.Bubble);
        // The pages and the sheets over them.
        AddHandler(ScrollViewer.ScrollChangedEvent, (_, e) =>
        {
            if (e.OffsetDelta != default) (Application.Current as App)?.Scrolling.Moved();
        }, RoutingStrategies.Bubble, handledEventsToo: true);
    }

    /// <summary>
    /// Gets or sets the system gesture areas; the swipes of the mini player and of the cover and the seek bar stay out of them.
    /// They are read at every press, so a change of the navigation mode or of the orientation applies at once.
    /// </summary>
    public ISystemGestureInsets? GestureInsets { get; set; } = Ui.Service<ISystemGestureInsets>();

    /// <summary>
    /// Gets the kind of the last change of tab.
    /// </summary>
    public TransitionKind? LastTabTransition { get; private set; }

    /// <summary>
    /// Gets the kind of the last change inside a tab's stack.
    /// </summary>
    public TransitionKind? LastStackTransition { get; private set; }

    /// <summary>
    /// Gets the kind of the last opening or closing of «Сейчас играет».
    /// </summary>
    public TransitionKind? LastNowPlayingTransition { get; private set; }

    /// <summary>
    /// Gets the safe area and keyboard source; tests override it.
    /// </summary>
    public InsetsHost Insets => _insets;

    /// <summary>
    /// Gets the sheet host.
    /// </summary>
    public SheetHost Sheets => _sheets;

    /// <summary>
    /// Gets or sets the clock of the lyrics' follow state and of the timed hints of «Сейчас играет».
    /// </summary>
    public TimeProvider Clock
    {
        get => _clock;
        set
        {
            _clock = value;
            if (_nowPlaying is not null)
            {
                _nowPlaying.Clock = value;
            }
        }
    }

    /// <inheritdoc />
    public bool IsKeyboardOpen => _insets.Keyboard > 0 && _topLevel?.FocusManager?.GetFocusedElement() is TextBox;

    /// <inheritdoc />
    public bool HasSheet => _rowSheets.IsOpen || _sheets.IsOpen || _model?.NowPlaying?.LyricsTakeBack == true;

    /// <summary>
    /// Gets the panel of a tab.
    /// </summary>
    /// <param name="tab">
    /// The tab.
    /// </param>
    /// <returns>
    /// The panel that holds the tab's top page.
    /// </returns>
    public Grid TabPanel(TabViewModel tab) => _tabPanels[tab];

    /// <inheritdoc />
    public void HideKeyboard()
    {
        // Moving the focus off the field hides the keyboard.
        _sheets.Focusable = true;
        _sheets.Focus();
        _sheets.Focusable = false;
    }

    /// <inheritdoc />
    public void CloseTopSheet()
    {
        // The menu of a queue row lies over the queue sheet: «назад» closes the menu first.
        if (_rowSheets.IsOpen)
        {
            _rowSheets.TryCloseTop();
        }
        else if (_sheets.IsOpen)
        {
            _sheets.TryCloseTop();
        }
        else
        {
            // A selection of lines goes first; the page of the lyrics goes with the next «назад».
            _model?.NowPlaying?.BackFromLyrics();
        }
    }

    /// <inheritdoc />
    public void FinishTransitions()
    {
        _transition?.Cancel();
        _transition = null;

        // The cancelled transition settles its pages at once: settled later, it would hide a page the next one just showed.
        _running?.Finish();
        _running = null;
        PlayerSheet?.Finish();
        _finishLyrics?.Invoke();
    }

    /// <summary>
    /// Handles «назад»: exactly one layer per call.
    /// </summary>
    /// <returns>
    /// <see langword="true"/> when a layer of the app took it.
    /// </returns>
    public bool HandleBack() => _model?.HandleBack() == true;

    /// <inheritdoc />
    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        Disconnect();
        _model = DataContext as ShellViewModel;
        Build();
        if (this.IsAttachedToVisualTree())
        {
            Connect();
        }
    }

    /// <inheritdoc />
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);

        // The system back gesture reaches the top level first.
        _topLevel = TopLevel.GetTopLevel(this);
        if (_topLevel is not null)
        {
            _topLevel.BackRequested += OnBackRequested;
        }

        _insets.Attach(_topLevel);

        // Drawing behind the bars changes the window flags; the bars get their look again after that.
        ActualThemeVariantChanged += OnBarsThemeChanged;
        ApplySystemBars();
        if ((Application.Current as App)?.Theme is { } theme) theme.AccentChanged += TintMiniPlayer;
        Ui.Service<SheetPresenter>()?.Attach(_sheets);
        (Ui.Service<IImportPicker>() as AvaloniaImportPicker)?.Window.Attach(_topLevel);
        (Ui.Service<PocketMusic.Imports.IHistoryFilePicker>() as AvaloniaHistoryFilePicker)?.Window.Attach(_topLevel);
        Connect();
    }

    /// <inheritdoc />
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        ActualThemeVariantChanged -= OnBarsThemeChanged;
        if ((Application.Current as App)?.Theme is { } theme) theme.AccentChanged -= TintMiniPlayer;
        Disconnect();
        Ui.Service<SheetPresenter>()?.Detach(_sheets);
        if (_topLevel is not null)
        {
            _topLevel.BackRequested -= OnBackRequested;
            (Ui.Service<IImportPicker>() as AvaloniaImportPicker)?.Window.Detach(_topLevel);
            (Ui.Service<PocketMusic.Imports.IHistoryFilePicker>() as AvaloniaHistoryFilePicker)?.Window.Detach(_topLevel);
            _insets.Attach(null);
            _topLevel = null;
        }

        base.OnDetachedFromVisualTree(e);
    }

    private void Build()
    {
        PlayerSheet = null;
        _mini = null;
        _wideControls = null;
        _nowPlaying = null;
        _miniSlot.Child = null;
        _page.Children.Clear();
        _content.Children.Clear();
        _statusSlot.Children.Clear();
        _statusDock.Children.Clear();
        (_statusSlot.Parent as Panel)?.Children.Remove(_statusSlot);
        _tabHost.Children.Clear();
        _tabButtons.Children.Clear();
        _side.Children.Clear();
        _queueColumn.TryCloseTop();
        _tabPanels.Clear();
        _tabButtonsById.Clear();
        _nowPlayingLayer.Children.Clear();
        _lyricsLayer.Children.Clear();
        _lyricsCover?.Dispose();
        _lyricsCover = null;
        _aboveSheets.Children.Clear();
        if (_model is not { } model)
        {
            return;
        }

        // Status strips sit in the slot above the content of the tab.
        _scanStatus = new ScanStatusStripView { Name = "ScanStatus", DataContext = model.ScanStatus };
        UpdateScanLocation();
        _statusSlot.Children.Add(_scanStatus);
        _importStatus = new ImportStatusStripView { Name = "ImportStatus", DataContext = model.ImportStatus, IsVisible = false };
        _statusSlot.Children.Add(_importStatus);
        DockPanel.SetDock(_statusDock, Dock.Top);
        _statusDock.Children.Add(_statusSlot);
        _content.Children.Add(_statusDock);
        _content.Children.Add(_tabHost);
        _page.Place(_content, 1);

        foreach (var tab in model.Tabs)
        {
            var panel = new Grid { Name = "Tab." + tab.Id, IsVisible = tab.IsSelected };
            _tabPanels[tab] = panel;
            panel.Children.Add(Adopt(tab.Stack.Top.GetOrCreateView()));
            _tabHost.Children.Add(panel);
        }

        // Mini player and tab bar.
        if (model.MiniPlayer is { } mini)
        {
            _mini = new MiniPlayerView(mini);
            _mini.Swipe.Exclusion = new GestureZone(this);
            var bar = new Grid { Children = { _mini } };
            if (!HostFeatures.Current.IsPhone)
            {
                _wideControls = new WidePlayerControls(_mini, mini.Session, model.NowPlaying, Ui.Service<IPlayerVolume>()) { IsVisible = false };
                _wideControls.LyricsRequested += OpenLyricsFromBar;
                _wideControls.QueueRequested += ToggleQueue;
                _wideControls.MenuRequested += () => _nowPlaying?.ShowMenu();
                _mini.ArtistRequested += () => _nowPlaying?.OpenArtist(_mini);
                // The cover in the bar and the button at its other end open the full player and close it again.
                _mini.Toggle = () =>
                {
                    if (model.IsNowPlayingOpen) model.CloseNowPlaying();
                    else mini.Open();
                };
                _wideControls.ShowExpanded(model.IsNowPlayingOpen);
                bar.Children.Add(_wideControls);
            }
            _miniSlot.Child = bar;
            _miniSlot.Role(Border.BackgroundProperty, "Surface1");
        }

        _page.Place(_miniSlot, 0, 1);
        BuildTabBar(model);
        _page.Place(_tabBar, 0, 2);
        if (!HostFeatures.Current.IsPhone)
        {
            Grid.SetRowSpan(_queueColumn, 2);
            _page.Place(_queueColumn, 2);
        }

        ArrangeTabs(anew: true);

        // «Сейчас играет» is always dark: a dark area under light system bar icons.
        if (model.NowPlaying is { } nowPlaying)
        {
            _nowPlaying = new NowPlayingView(nowPlaying) { Snackbars = model.Snackbars, Clock = Clock };
            if (model.CarMode is { } car)
                _nowPlaying.OpenCarMode = car.Controller.OpenManually;
            _nowPlaying.SetGestureExclusion(new GestureZone(this));
            if (_mini is not null)
            {
                PlayerSheet = new NowPlayingSheet(model, _nowPlayingLayer, _tabBar, _mini, _nowPlaying, _coverLayer, UpdateCovered, () => _wide);
            }
            _nowPlayingLayer.Children.Add(new ThemeVariantScope { RequestedThemeVariant = ThemeVariant.Dark, Child = _nowPlaying });
            _lyricsLayer.Children.Add(new ThemeVariantScope { Name = "LyricsScope", RequestedThemeVariant = ThemeVariant.Dark });
        }

        PlacePlayer();
        _page.Children.Add(_nowPlayingLayer);
        Overlay(_lyricsLayer);
        Overlay(_coverLayer);

        // The first-run step «Ваша музыка» covers everything; «Дайте доступ» replaces only the content of the tabs.
        _gate = new AccessGateView { Name = "AccessGate", DataContext = model.AccessGate };
        _page.Place(_gate, 1);
        if (model.Tabs.First(tab => tab.Id == TabId.Home).Stack.Root.ViewModel is HomeViewModel home && home.CanOpenSettings)
        {
            _gateSettings = Ui.IconButton(Icons.Settings, ShellTexts.Settings, home.OpenSettings);
            _gateSettings.Name = "AccessGateSettingsButton";
            _gateSettings.HorizontalAlignment = HorizontalAlignment.Right;
            _gateSettings.VerticalAlignment = VerticalAlignment.Top;
            _page.Place(_gateSettings, 1);
        }

        // The downloads need no collection: the way to them stays when the access screen covers «Библиотека».
        if (model.Downloads is { } downloads)
        {
            _gateDownloads = new DownloadsButton(downloads, model.Navigator)
            {
                Name = "AccessGateDownloads",
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
            };
            _page.Place(_gateDownloads, 1);
        }

        // Screens of the data safety change and the step «Где музыка».
        _safety = new Grid { Name = "SafetyOverlays", DataContext = model.Safety, IsVisible = model.Safety is not null };
        if (model.Safety is { } safety)
        {
            _safety.Children.Add(new RestoreOfferView { Name = "RestoreOffer", DataContext = safety.RestoreOffer });
            _safety.Children.Add(new RestoreView { Name = "Restore", DataContext = safety.Restore });
            _safety.Children.Add(new DatabaseProblemView { Name = "DatabaseProblem", DataContext = safety.DatabaseProblem });
        }

        Overlay(_safety);
        _folders = new FolderStepView { Name = "FolderStep", DataContext = model.FolderStep, IsVisible = false };
        Overlay(_folders);

        if (model.Snackbars is { } snackbars)
        {
            _snackbarHost = new SnackbarHost(snackbars) { Name = "Snackbars" };
            _snackbarHost.PropertyChanged += (_, e) =>
            {
                if (e.Property == IsVisibleProperty && e.NewValue is true)
                {
                    UpdateSnackbarSlot();
                }

                if (e.Property == IsVisibleProperty)
                {
                    Dispatcher.UIThread.Post(UpdateSnackbarInset, DispatcherPriority.Loaded);
                }
            };
            _snackbarHost.SizeChanged += (_, _) => Dispatcher.UIThread.Post(UpdateSnackbarInset, DispatcherPriority.Loaded);
            _aboveSheets.Children.Add(_snackbarHost);
        }

        RegisterNames(_sheets);
        RegisterNames(_aboveSheets);
    }

    /// <summary>
    /// The shell is built in code: its named parts join its name scope so <c>FindControl</c> finds them, as in a XAML view. The
    /// parts of a XAML view keep their own scope. Only the permanent parts join: the pages of the tabs come and go, so the scope
    /// does not keep a page after it was closed.
    /// </summary>
    /// <param name="root">
    /// Where to start.
    /// </param>
    private void RegisterNames(ILogical root)
    {
        foreach (var child in root.LogicalChildren)
        {
            if (child is Control { Name: { } name } control && _names.Find(name) is null)
            {
                _names.Register(name, control);
            }

            if (child is StyledElement element && NameScope.GetNameScope(element) is not null)
            {
                continue;
            }

            if (child == _tabHost || child == _lyricsLayer)
            {
                continue;
            }

            RegisterNames(child);
        }
    }

    /// <summary>
    /// The scan and import strips normally sit below the title, with the scan height reserved even when idle.
    /// Library health hosts the slot in its bottom margin so hiding the scan leaves no gap above the rows.
    /// </summary>
    private void HostStatus()
    {
        if (_model is not { } model)
        {
            return;
        }

        var page = model.SelectedTab.Stack.Top.View;
        var header = page as RootHeader ?? page?.GetLogicalDescendants().OfType<RootHeader>().FirstOrDefault();
        var target = header?.StatusSlot ?? _statusDock;
        if (_statusSlot.Parent == target)
        {
            return;
        }

        (_statusSlot.Parent as Panel)?.Children.Remove(_statusSlot);
        target.Children.Add(_statusSlot);
    }

    /// <summary>
    /// The pages outlive the shell: when Android recreates the activity (a new navigation mode, a new theme), the new shell takes
    /// them over from the old one, which may still hold them.
    /// </summary>
    /// <param name="page">
    /// The page of a stack entry.
    /// </param>
    /// <returns>
    /// The same page, free of its old parent.
    /// </returns>
    private static Control Adopt(Control page)
    {
        (page.Parent as Panel)?.Children.Remove(page);
        return page;
    }

    private void Overlay(Control control)
    {
        Grid.SetRowSpan(control, 3);
        Grid.SetColumnSpan(control, 3);
        _page.Children.Add(control);
    }

    /// <summary>
    /// A wide window has the tabs in a column at the left and the player along the whole bottom; a narrow one looks like the phone.
    /// </summary>
    /// <param name="anew">
    /// Whether the parts have just been built.
    /// </param>
    private void ArrangeTabs(bool anew = false)
    {
        var wide = !HostFeatures.Current.IsPhone && Bounds.Width >= WideFrom;
        var room = wide && Bounds.Width >= SidebarFrom;
        var sidebar = room && !_narrowSide;
        // The page has no room for the names in a smaller window: the button would do nothing there.
        if (_sideToggle is not null) _sideToggle.IsVisible = room;
        _nowPlaying?.StandOverBar(wide);
        if (wide == _wide && sidebar == _sidebar && !anew)
        {
            return;
        }

        _wide = wide;
        _sidebar = sidebar;
        Grid.SetColumnSpan(_miniSlot, 3);
        Grid.SetRow(_miniSlot, wide ? 2 : 1);
        Grid.SetRow(_tabBar, wide ? 0 : 2);
        Grid.SetRowSpan(_tabBar, wide ? 2 : 1);
        Grid.SetColumnSpan(_tabBar, wide ? 1 : 3);
        Grid.SetColumn(_content, wide ? 1 : 0);
        Grid.SetColumnSpan(_content, wide ? 1 : 3);
        _tabBar.Width = sidebar ? SidebarWidth : wide ? RailWidth : double.NaN;
        var tabs = _tabButtonsById.Count;
        _tabButtons.Height = wide ? tabs * SidebarTabHeight : TabBarHeight;
        _tabButtons.VerticalAlignment = wide ? VerticalAlignment.Top : VerticalAlignment.Stretch;
        _tabButtons.Margin = wide ? new Thickness(8, 4, 8, 0) : default;
        _tabButtons.ColumnDefinitions = new(wide ? "*" : string.Join(',', Enumerable.Repeat("*", tabs)));
        _tabButtons.RowDefinitions = new(wide ? string.Join(',', Enumerable.Repeat("*", tabs)) : "*");
        foreach (var (tab, button) in _tabButtonsById)
        {
            Grid.SetColumn(button, wide ? 0 : tab.Position - 1);
            Grid.SetRow(button, wide ? tab.Position - 1 : 0);
            if (button.Content is StackPanel { Children: [_, TextBlock label] } face)
            {
                face.Orientation = sidebar ? Orientation.Horizontal : Orientation.Vertical;
                face.Spacing = sidebar ? 16 : 2;
                label.IsVisible = sidebar || !wide;
                ToolTip.SetTip(button, wide && !sidebar ? tab.Title : null);
                ToolTip.SetPlacement(button, PlacementMode.Right);
                label.FontSize = sidebar ? 15 : 12;
                label.VerticalAlignment = sidebar ? VerticalAlignment.Center : VerticalAlignment.Stretch;
                button.HorizontalContentAlignment = sidebar ? HorizontalAlignment.Left : HorizontalAlignment.Center;
                button.Padding = new Thickness(sidebar ? 16 : 0, 0);
            }

            UpdateTabButton(tab);
        }

        PlacePlayer();
        ShowSidebar(wide, sidebar, room);
        if (_wideControls is not null && _mini is not null)
        {
            if (wide) (_mini.Parent as Grid)?.Children.Remove(_mini);
            _wideControls.HoldTrack(wide);
            if (!wide && _wideControls.Parent is Grid bar && !bar.Children.Contains(_mini)) bar.Children.Insert(0, _mini);
            _wideControls.IsVisible = wide;
        }

        if (!wide)
        {
            _queueColumn.TryCloseTop();
        }

        if (_mini is not null)
        {
            _mini.IsTinted = !wide;
        }

        if (_gate is not null)
        {
            UpdateCovered();
        }
    }

    // The full player of a wide window leaves its bar and the queue beside it in sight.
    private void PlacePlayer()
    {
        Grid.SetRowSpan(_nowPlayingLayer, _wide ? 2 : 3);
        Grid.SetColumnSpan(_nowPlayingLayer, _wide ? 2 : 3);
        _nowPlaying?.StandOverBar(_wide);
    }

    private void ShowSidebar(bool shown, bool names, bool room)
    {
        if (!shown)
        {
            _side.Children.Clear();
            _sideToggle = null;
            _sidePlaylists = null;
            _tabBar.Child = _tabButtons;
            return;
        }

        if (_tabBar.Child != _side || _side.Children.Count == 0) FillSide();
        _sidePlaylists?.ShowNames(names);
        if (_sideToggle is null) return;
        var label = names ? Strings.Sidebar_Collapse : Strings.Sidebar_Expand;
        _sideToggle.IsVisible = room;
        _sideToggle.HorizontalAlignment = names ? HorizontalAlignment.Right : HorizontalAlignment.Center;
        ((PmIcon)_sideToggle.Content!).Text = names ? Icons.LeftPanelClose : Icons.LeftPanelOpen;
        AutomationProperties.SetName(_sideToggle, label);
        ToolTip.SetTip(_sideToggle, label);
    }

    private void FillSide()
    {
        _tabBar.Child = _side;
        _sideToggle = Ui.IconButton(Icons.LeftPanelClose, Strings.Sidebar_Collapse, () =>
        {
            _narrowSide = !_narrowSide;
            Ui.Service<IAppSettings>()?.Set(NarrowSideKey, _narrowSide ? "1" : "0");
            ArrangeTabs();
        });
        _sideToggle.Name = "SidebarToggle";
        _sideToggle.Width = _sideToggle.Height = _sideToggle.MinWidth = _sideToggle.MinHeight = 36;
        _sideToggle.Margin = new Thickness(8, 8, 8, 0);
        DockPanel.SetDock(_sideToggle, Dock.Top);
        _side.Children.Add(_sideToggle);
        DockPanel.SetDock(_tabButtons, Dock.Top);
        _side.Children.Add(_tabButtons);
        if (Ui.Service<Library.LibraryActions>() is { } library)
            _side.Children.Add(_sidePlaylists = new Library.SidebarPlaylists(library));
        else
            _side.LastChildFill = false;
    }

    // The queue of a wide window is a column of the page: the list goes on being used beside it.
    private void ToggleQueue()
    {
        if (_queueColumn.IsOpen)
        {
            _queueColumn.TryCloseTop();
            return;
        }

        if (_model?.NowPlaying is not { } nowPlaying) return;
        var list = new QueueSheetView(nowPlaying.Queue);
        list.RowMenuRequested += (row, source) => ShowQueueRowMenu(nowPlaying, row, source);
        _queueColumn.IsVisible = true;
        _queueColumn.Show(PlayerSheets.Queue(nowPlaying.Queue, _queueColumn, list, _sheets));
        _wideControls?.ShowQueueOpen(true);
    }

    // The words belong to the full player: the bar opens both at once.
    private void OpenLyricsFromBar()
    {
        if (_model is not { } model) return;
        if (!model.IsNowPlayingOpen)
        {
            model.OpenNowPlaying();
            PlayerSheet?.Finish();
        }

        OnLyricsRequested();
    }

    private void BuildTabBar(ShellViewModel model)
    {
        _tabBar.Role(Border.BackgroundProperty, "Surface1");
        _tabBar.Child = _tabButtons;
        AutomationProperties.SetAccessibilityView(_tabBar, AccessibilityView.Content);
        foreach (var tab in model.Tabs)
        {
            var icon = new PmIcon { Text = tab.Glyph, HorizontalAlignment = HorizontalAlignment.Center };
            var label = new TextBlock
            {
                Text = tab.Title,
                MaxLines = 1,
                TextTrimming = TextTrimming.CharacterEllipsis,
                HorizontalAlignment = HorizontalAlignment.Center,
                FontSize = 12,
            };
            var button = new Button
            {
                Name = "TabButton." + tab.Id,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
                Padding = new Thickness(0),
                Content = new StackPanel { Spacing = 2, Children = { new Panel { Children = { icon, Dot(tab) } }, label } },
            };
            button.Classes.AddRange(["flat", "text"]);
            button.Click += (_, _) =>
            {
                var entering = model.SelectedTab != tab;
                model.SelectTab(tab.Id);
                // Raise the keyboard on a fresh search. Returning to results leaves them in view.
                if (entering && !model.IsTabContentGated && tab.Stack.Top.ViewModel is ISearchTabRoot { Query.Length: 0 } search)
                    search.FocusQueryAndSelectAll();
            };
            AutomationProperties.SetPositionInSet(button, tab.Position);
            AutomationProperties.SetSizeOfSet(button, tab.Count);
            _tabButtons.Children.Add(button);
            _tabButtonsById[tab] = button;
            UpdateTabButton(tab);
        }
    }

    private void UpdateTabButton(TabViewModel tab)
    {
        if (!_tabButtonsById.TryGetValue(tab, out var button)
            || button.Content is not StackPanel { Children: [Panel { Children: [PmIcon icon, Border dot] }, TextBlock label] })
        {
            return;
        }

        dot.IsVisible = tab.HasDot;
        AutomationProperties.SetName(button, tab.AccessibleName);
        AutomationProperties.SetItemStatus(button, tab.IsSelected ? Strings.Controls_Selected : string.Empty);
        icon.IsFilled = tab.IsSelected;
        var color = tab.IsSelected ? "Accent" : "Text.Secondary";
        // On a computer the button colors both, and the one under the pointer lights up.
        button.Classes.Set("nav", _wide);
        if (_wide && !tab.IsSelected)
        {
            icon.ClearValue(TextBlock.ForegroundProperty);
            label.ClearValue(TextBlock.ForegroundProperty);
        }
        else
        {
            icon.Role(TextBlock.ForegroundProperty, color);
            label.Role(TextBlock.ForegroundProperty, color);
        }

        label.FontWeight = tab.IsSelected ? FontWeight.SemiBold : FontWeight.Normal;
        if (_wide && tab.IsSelected) button.Role(BackgroundProperty, "Surface2");
        else button.ClearValue(BackgroundProperty);
    }

    // A static dot at the corner of the icon: something behind the tab waits for the owner.
    private static Border Dot(TabViewModel tab)
    {
        var dot = new Border
        {
            Name = "TabDot." + tab.Id,
            Width = 6,
            Height = 6,
            CornerRadius = new CornerRadius(3),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(24, 0, 0, 0),
            IsVisible = false,
        };
        dot.Role(Border.BackgroundProperty, "Accent");
        // The reason of the dot is part of the name of the tab, not a separate element.
        AutomationProperties.SetAccessibilityView(dot, AccessibilityView.Raw);
        return dot;
    }

    private void Connect()
    {
        if (_model is not { } model)
        {
            return;
        }

        // Android may open the next activity before it ends the last one: the shell of that one stops listening here, or both would
        // answer the same change and take the pages from each other.
        var previous = model.Surface as ShellView;
        model.Surface = this;
        if (previous != this) previous?.Disconnect();
        model.PropertyChanged += OnModelChanged;
        model.ScrollToTopRequested += OnScrollToTopRequested;
        foreach (var tab in model.Tabs)
        {
            tab.Stack.Changed += OnStackChanged;
            tab.PropertyChanged += OnTabChanged;
        }

        model.AccessGate.PropertyChanged += OnOverlayChanged;
        model.ScanStatus.PropertyChanged += OnScanStatusChanged;
        if (model.ImportStatus is { } importStatus)
        {
            importStatus.PropertyChanged += OnOverlayChanged;
        }

        if (model.FolderStep is { } folderStep)
        {
            folderStep.PropertyChanged += OnOverlayChanged;
        }

        if (model.MiniPlayer is { } mini)
        {
            mini.PropertyChanged += OnOverlayChanged;
        }

        if (model.NowPlaying is { } nowPlaying)
        {
            nowPlaying.LayerRequested += ShowLayer;
            nowPlaying.PropertyChanged += OnNowPlayingChanged;
            nowPlaying.LyricsReplaced += ShowLyrics;
            _nowPlaying!.LyricsRequested += OpenLyricsFromBar;
            _nowPlaying.WideChanged += RehostLyrics;
        }

        if (model.ImportStatus?.Sheet is { } importSheet)
        {
            importSheet.PropertyChanged += OnImportSheetChanged;
        }

        if (model.CarMode is { } car)
            car.Controller.PropertyChanged += OnCarChanged;
        _sheets.Closed += OnSheetClosed;
        FollowPageColors(model.SelectedTab.Stack.Top.View);
        UpdateCovered();
        ApplyInsets();

        // The view models outlive a recreated activity: what was open stays open in the new shell. The layers are in the tree by then.
        Dispatcher.UIThread.Post(() =>
        {
            SyncImportSheet();
            SyncLyrics();
        });
    }

    private void Disconnect()
    {
        if (_model is not { } model)
        {
            return;
        }

        _layerRequest++;
        FinishTransitions();
        if (_colored is { } colored)
        {
            colored.PropertyChanged -= OnPagePropertyChanged;
            _colored = null;
        }

        // The header of a page lives on in the next shell, which brings strips of its own.
        (_statusSlot.Parent as Panel)?.Children.Remove(_statusSlot);
        if (ReferenceEquals(model.Surface, this))
        {
            model.Surface = null;
            Ui.Ambient?.SetPage(null);
        }

        if (model.CarMode is { } car)
        {
            car.Controller.PropertyChanged -= OnCarChanged;
            if (model.Surface is null) car.Controller.SetVisible(false);
            if (_carQuestion is not null)
            {
                _carQuestion = null;
                _sheets.TryCloseTop();
            }
            _carLayer.Child = null;
            _carLayer.IsVisible = false;
            _rowSheets.IsVisible = true;
            _carReturnFocus = null;
            if (model.Surface is null) model.IsCarModeOpen = false;
        }
        model.PropertyChanged -= OnModelChanged;
        model.ScrollToTopRequested -= OnScrollToTopRequested;
        foreach (var tab in model.Tabs)
        {
            tab.Stack.Changed -= OnStackChanged;
            tab.PropertyChanged -= OnTabChanged;
        }

        model.AccessGate.PropertyChanged -= OnOverlayChanged;
        model.ScanStatus.PropertyChanged -= OnScanStatusChanged;
        if (model.ImportStatus is { } importStatus)
        {
            importStatus.PropertyChanged -= OnOverlayChanged;
        }

        if (model.FolderStep is { } folderStep)
        {
            folderStep.PropertyChanged -= OnOverlayChanged;
        }

        if (model.MiniPlayer is { } mini)
        {
            mini.PropertyChanged -= OnOverlayChanged;
        }

        if (model.NowPlaying is { } nowPlaying)
        {
            nowPlaying.LayerRequested -= ShowLayer;
            nowPlaying.PropertyChanged -= OnNowPlayingChanged;
            nowPlaying.LyricsReplaced -= ShowLyrics;
            if (_nowPlaying is not null)
            {
                _nowPlaying.LyricsRequested -= OpenLyricsFromBar;
                _nowPlaying.WideChanged -= RehostLyrics;
            }
        }

        if (model.ImportStatus?.Sheet is { } importSheet)
        {
            importSheet.PropertyChanged -= OnImportSheetChanged;
        }

        _sheets.Closed -= OnSheetClosed;
    }

    private void OnBackRequested(object? sender, RoutedEventArgs e)
    {
        if (HandleBack())
        {
            e.Handled = true;
        }
    }

    private void OnTabChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is TabViewModel tab && e.PropertyName is nameof(TabViewModel.IsSelected) or nameof(TabViewModel.AccessibleName))
        {
            UpdateTabButton(tab);
        }
    }

    private void OnModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(ShellViewModel.SelectedTab):
                SwitchTab();
                UpdateCovered();
                break;
            case nameof(ShellViewModel.IsNowPlayingOpen):
                ToggleNowPlaying();
                break;
            case nameof(ShellViewModel.IsInBackground):
                UpdateCarMode();
                break;
            case nameof(ShellViewModel.IsContentCovered) or nameof(ShellViewModel.IsTabContentGated) or nameof(ShellViewModel.IsOnboardingStep):
                UpdateCovered();
                break;
        }
    }

    private void OnOverlayChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(AccessGateViewModel.Mode) or nameof(AccessGateViewModel.IsVisible))
        {
            UpdateCovered();
        }
    }

    /// <summary>
    /// A tab changes by a crossfade of 180 ms, without haptic feedback; the stacks of the other tabs stay alive.
    /// </summary>
    private void SwitchTab()
    {
        if (_model is not { } model)
        {
            return;
        }

        UpdateScanLocation();
        var kind = Ui.Animations ? TransitionKind.CrossFade : TransitionKind.ReducedFade;
        LastTabTransition = kind;
        var to = _tabPanels[model.SelectedTab];
        var from = _tabPanels.Values.FirstOrDefault(panel => panel != to && panel.IsVisible);
        foreach (var panel in _tabPanels.Values.Where(panel => panel != to && panel != from))
        {
            panel.IsVisible = false;
        }

        to.IsVisible = true;
        FollowPageColors(model.SelectedTab.Stack.Top.View);
        HostStatus();
        Run(new PageTransition(kind), from, to);
    }

    private void Run(PageTransition transition, Visual? from, Visual? to)
    {
        FinishTransitions();
        var run = new CancellationTokenSource();
        _transition = run;
        _running = transition;
        _ = transition.Start(from, to, true, run.Token);
    }

    /// <summary>
    /// Gets whether the page on top of the selected tab takes the whole screen.
    /// </summary>
    private bool IsFullScreenOnTop => _model?.SelectedTab.Stack.Top.View is { } page && FullScreenPage.GetIsFullScreen(page);

    private void OnScanStatusChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ScanStatusStripViewModel.IsVisible))
            UpdateScanLocation();
    }

    private void UpdateScanLocation()
    {
        if (_scanStatus is null || _model is null)
            return;
        _scanStatus.IsVisible = _model.SelectedTab.Stack.Top.ViewModel switch
        {
            PocketMusic.Library.LibraryScreenModel { Target: null } => false,
            Health.HealthReportViewModel => _model.ScanStatus.IsVisible,
            // Only the roots show a scan: on a page over them its line would be an empty stripe above the content.
            _ => !_model.SelectedTab.Stack.CanPop,
        };
    }

    private void OnStackChanged(StackChange change)
    {
        if (_model is not { } model)
        {
            return;
        }

        UpdateScanLocation();
        var tab = model.Tabs.First(t => t.Stack.Top == change.To);
        UpdateCovered();
        var panel = _tabPanels[tab];
        if (change.Kind == StackChangeKind.Push)
        {
            change.From.ScrollAnchor = ScrollerOf(change.From.View)?.Offset;
        }

        var toView = change.To.GetOrCreateView();
        if (!panel.Children.Contains(toView))
        {
            panel.Children.Add(Adopt(toView));
        }

        if (tab.IsSelected) FollowPageColors(toView);

        // The page now on top may take the whole screen, or the one that did has gone.
        UpdateCovered();
        var fromView = change.From.View ?? panel.Children.FirstOrDefault(child => child != toView);
        var kind = !Ui.Animations ? TransitionKind.ReducedFade
            : change.Kind == StackChangeKind.Push ? TransitionKind.ForwardSlide : TransitionKind.BackSlide;
        LastStackTransition = kind;
        toView.IsVisible = true;
        if (change.To.ScrollAnchor is { } anchor)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (ScrollerOf(toView) is { } scroller)
                {
                    scroller.Offset = anchor;
                }
            }, DispatcherPriority.Loaded);
        }

        // Pages under the top leave the tree: only the top page of each tab stays live, the others keep a scroll anchor.
        foreach (var stale in panel.Children.Where(child => child != toView && child != fromView).ToList())
        {
            panel.Children.Remove(stale);
        }

        if (fromView is null || !panel.Children.Contains(fromView))
        {
            return;
        }

        if (tab.IsSelected && panel.IsEffectivelyVisible)
        {
            var transition = new PageTransition(kind);
            Run(transition, fromView, toView);
            DispatcherTimer.RunOnce(() =>
            {
                // A quick «назад» may have made the old page the top again: only a page that is no longer on top leaves.
                if (tab.Stack.Top.View is { } live && live != fromView)
                {
                    Detach(panel, fromView, live);
                }
            }, transition.Duration + TimeSpan.FromMilliseconds(20));
        }
        else
        {
            Detach(panel, fromView, toView);
        }
    }

    private static void Detach(Grid panel, Control view, Control top)
    {
        if (view != top && panel.Children.Contains(view) && panel.Children.Contains(top))
        {
            panel.Children.Remove(view);
        }
    }

    private static ScrollViewer? ScrollerOf(Control? view) => view switch
    {
        null => null,
        ScrollViewer scroller => scroller,
        _ => view.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault(),
    };

    private void OnScrollToTopRequested(TabViewModel tab)
    {
        if (ScrollerOf(tab.Stack.Root.View) is { } scroller)
        {
            scroller.Offset = default;
        }
    }

    private void OnBarsThemeChanged(object? sender, EventArgs e) => ApplySystemBars();

    private void TintMiniPlayer(Core.Presentation.Color.Rgb accent) => _mini?.UpdateTint(accent);

    // The page on top may bring the colors of its cover later, when the cover has been read.
    private void FollowPageColors(Control? page)
    {
        if (_colored != page)
        {
            if (_colored is { } old) old.PropertyChanged -= OnPagePropertyChanged;
            if (page is not null) page.PropertyChanged += OnPagePropertyChanged;
            _colored = page;
        }

        Ui.Ambient?.SetPage(page?.GetValue(AmbientBackground.PageColorsProperty));
    }

    private void OnPagePropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == AmbientBackground.PageColorsProperty) FollowPageColors(_colored);
    }

    // The theme is that of the window: taken out of it, the shell itself turns light for a moment, and the shell of an activity that goes
    // would paint the clock black over the dark page of the next one.
    private void ApplySystemBars() =>
        Ui.Service<HostAppearance>()?.ApplyBars(_model?.IsNowPlayingOpen == true || _fullScreen
            || (_topLevel?.ActualThemeVariant ?? ActualThemeVariant) == ThemeVariant.Dark);

    private void ToggleNowPlaying()
    {
        if (_model is not { } model) return;
        var open = model.IsNowPlayingOpen;
        // Lyrics of the visit before may still be leaving with the player.
        if (open) _finishLyrics?.Invoke();
        LastNowPlayingTransition = !Ui.Animations ? TransitionKind.ReducedFade :
            open ? TransitionKind.SheetOpen : TransitionKind.SheetClose;
        if (!open)
        {
            model.NowPlaying?.CloseLyrics();
            // Beside the cover the lyrics leave with the player: without them its parts would jump while it slides away.
            if (model.NowPlaying?.LyricsBeside != true) _finishLyrics?.Invoke();
        }
        PlayerSheet?.Settle();
        ApplySystemBars();
        _wideControls?.ShowExpanded(open);
        if (open && _wide) return;
        if (open) _nowPlaying?.MenuButton.Focus();
        else _mini?.OpenButton.Focus();
    }

    /// <summary>
    /// While a step, a data safety screen or «Сейчас играет» covers the content, it is out of reach for touch, keyboard and the
    /// screen reader: hidden, not only disabled, because a raw accessibility view on a container still exposes its children.
    /// </summary>
    private void UpdateCovered()
    {
        if (_model is not { } model || _gate is null)
        {
            return;
        }

        var covered = model.IsContentCovered || model.AccessGate.Mode == AccessGateMode.FirstRun;
        var gated = model.IsTabContentGated;
        var moving = PlayerSheet?.Active == true;
        var under = model.IsNowPlayingOpen && !moving;
        var full = !covered && !gated && IsFullScreenOnTop;
        _statusSlot.IsVisible = !covered && !gated && !under && !full;
        HostStatus();
        _tabHost.IsVisible = !covered && !gated && !under;
        _miniSlot.IsVisible = !covered && model.MiniPlayer?.IsVisible == true && (!under || _wide) && !full;
        _tabBar.IsVisible = !covered && !under && !full;
        if (full != _fullScreen)
        {
            // A full-screen page reaches under the system bars: it gets the safe area, and the bars its dark look.
            _fullScreen = full;
            ApplyInsets();
            ApplySystemBars();
        }
        if (_importStatus is not null)
        {
            _importStatus.IsVisible = model.ImportStatus?.IsVisible == true;
        }

        if (_folders is not null)
        {
            // «Где музыка» waits for its turn: a backup offer found at the same time comes first.
            _folders.IsVisible = model.FolderStep is { IsVisible: true } folders && (folders.IsRescan || model.ShowsStep(OnboardingStep.Folders));
        }

        _gate.IsVisible = gated || model.AccessGate.Mode == AccessGateMode.FirstRun;
        if (_gateSettings is not null)
        {
            _gateSettings.IsVisible = !covered && gated && model.SelectedTab.Id == TabId.Home
                && model.AccessGate.Mode == AccessGateMode.Gate;
        }
        if (_gateDownloads is not null)
        {
            _gateDownloads.IsVisible = !covered && gated && !under && model.SelectedTab.Id == TabId.Library;
        }
        var whole = model.AccessGate.Mode == AccessGateMode.FirstRun;
        Grid.SetRowSpan(_gate, whole ? 3 : 1);
        Grid.SetColumn(_gate, _wide && !whole ? 1 : 0);
        Grid.SetColumnSpan(_gate, _wide && !whole ? 1 : 3);
        PadGate(_insets.SafeArea);
        _nowPlayingLayer.IsVisible = (model.IsNowPlayingOpen || moving) && !covered;
        _coverLayer.IsVisible = !covered;
        UpdateCarMode();
        UpdateSnackbarSlot();
    }

    /// <summary>
    /// The system gesture areas at the edges of the window the shell fills.
    /// </summary>
    /// <param name="view">
    /// The shell.
    /// </param>
    private sealed class GestureZone(ShellView view) : IGestureExclusion
    {
        public bool Contains(double x, double y) =>
            view.GestureInsets is { } insets && new SystemGestureExclusion(insets, view.WindowSize).Contains(x, y);
    }

    private (double Width, double Height) WindowSize() =>
        _topLevel is { } top ? (top.ClientSize.Width, top.ClientSize.Height) : (Bounds.Width, Bounds.Height);

    private void ApplyInsets()
    {
        // The window of an activity that goes may still change; the pages follow the window of the next one by then.
        if (_model?.Surface is { } shown && shown != this)
        {
            return;
        }

        var safe = _insets.SafeArea;

        // The keyboard covers the mini player and the tab bar first; whatever it covers above them the tab content gives up.
        var keyboard = _insets.Keyboard;
        var below = BelowContent;
        _content.Margin = _fullScreen ? default : new Thickness(safe.Left, safe.Top, safe.Right, Math.Max(0, keyboard - below) + _snackbarInset);
        foreach (var tab in _model?.Tabs ?? [])
        {
            if (tab.Stack.Top.View is { } top && FullScreenPage.GetIsFullScreen(top))
            {
                FullScreenPage.SetInsets(top, _fullScreen && tab.IsSelected ? safe : default);
            }
        }
        _miniSlot.Margin = new Thickness(safe.Left, 0, safe.Right, 0);
        _tabBar.Padding = new Thickness(safe.Left, 0, safe.Right, safe.Bottom);

        // These pages keep their content off the bars themselves: their own background goes on below them, not a strip of the page beneath.
        foreach (var overlay in (_safety?.Children.OfType<UserControl>() ?? []).Append(_folders))
        {
            if (overlay is RestoreView restore)
            {
                restore.SetInsets(safe, keyboard);
            }
            else if (overlay is not null)
            {
                overlay.Padding = safe;
            }
        }

        PadGate(safe);

        foreach (var corner in new Control?[] { _gateSettings, _gateDownloads })
        {
            if (corner is not null)
            {
                corner.Margin = new Thickness(0, safe.Top + 16, safe.Right + 16, 0);
            }
        }

        _carLayer.Padding = safe;
        _nowPlaying?.SetInsets(safe);
        _lyrics?.SetInsets(safe);
        _sheets.BottomInset = safe.Bottom;
        _sheets.KeyboardInset = _insets.Keyboard;
        _sheets.SafeArea = safe;
        _rowSheets.BottomInset = safe.Bottom;
        _rowSheets.KeyboardInset = _insets.Keyboard;
        _rowSheets.SafeArea = safe;
        UpdateSnackbarSlot();
        BringFocusIntoView();
    }

    // On the first run the page takes the whole window; otherwise the tab bar below it covers the bottom inset.
    private void PadGate(Thickness safe)
    {
        if (_gate is not null)
        {
            _gate.Padding = _model?.AccessGate.Mode == AccessGateMode.FirstRun ? safe : new Thickness(safe.Left, safe.Top, safe.Right, 0);
        }
    }

    /// <summary>
    /// While the keyboard is open, scrolls the focused field of the tab content above it once the layout has settled.
    /// </summary>
    private void BringFocusIntoView()
    {
        if (_insets.Keyboard <= 0)
        {
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            if (_insets.Keyboard > 0 && _topLevel?.FocusManager?.GetFocusedElement() is TextBox field && _content.IsVisualAncestorOf(field))
            {
                field.BringIntoView();
            }
        }, DispatcherPriority.Loaded);
    }

    /// <summary>
    /// Keeps the tab content above a message that covers its bottom: the content gives up the covered strip, and a list at its end
    /// keeps its last row in sight while the message shows.
    /// </summary>
    internal void UpdateSnackbarInset()
    {
        var inset = 0.0;
        if (_snackbarHost is { IsVisible: true } host && host.Bounds.Height > 0 && !_fullScreen && _model?.IsNowPlayingOpen != true
            && !_sheets.IsOpen && !_rowSheets.IsOpen
            // The small message of a computer floats over the page, which does not move for it.
            && HostFeatures.Current.IsPhone
            // Its laid-out place, not the slide of its entrance.
            && host.GetVisualParent() is { } parent && parent.TranslatePoint(new Point(0, host.Bounds.Top), this) is { } top)
        {
            // Measured against where the content ends without any strip given up (above the mini player and the tab bar, or above
            // the keyboard), not against its current edge: the same message always gives the same strip, so the update settles
            // even when no layout pass runs between two updates.
            inset = Math.Max(0, ContentBottomWithoutSnackbar() - top.Y);
        }

        if (Math.Abs(inset - _snackbarInset) < 0.5)
        {
            return;
        }

        // A list at its end stays at its end, so its last row stays in sight; any other list stays where it is, so nothing moves
        // under the finger.
        var atEnd = inset > _snackbarInset
            ? _content.GetVisualDescendants().OfType<ScrollViewer>()
                .Where(scroller => scroller.IsEffectivelyVisible && scroller.Offset.Y >= scroller.Extent.Height - scroller.Viewport.Height - 1)
                .ToList()
            : [];
        _snackbarInset = inset;
        if (inset <= 0)
        {
            _pinnedToEnd.Clear();
            _endCorrections = 0;
        }

        _pinnedToEnd.UnionWith(atEnd);
        ApplyInsets();
        if (atEnd.Count > 0)
        {
            Dispatcher.UIThread.Post(() =>
            {
                foreach (var scroller in atEnd)
                {
                    scroller.Offset = scroller.Offset.WithY(Math.Max(0, scroller.Extent.Height - scroller.Viewport.Height));
                }
            }, DispatcherPriority.Loaded);
        }
    }

    private double _snackbarInset;

    // The tabs at the side take nothing from the height of the content.
    private double BelowContent => (_miniSlot.IsVisible ? _miniSlot.Bounds.Height : 0) + (_tabBar.IsVisible && !_wide ? _tabBar.Bounds.Height : 0);

    private double ContentBottomWithoutSnackbar()
    {
        var below = BelowContent;
        return Bounds.Height - Math.Max(below, _insets.Keyboard);
    }

    private readonly HashSet<ScrollViewer> _pinnedToEnd = [];

    /// <summary>
    /// While a message shows, a list that was at its end stays at its end when its rows change (a playlist reloads with the row just
    /// added), until the owner scrolls it: the last row stays in sight above the message, not under its edge.
    /// </summary>
    /// <param name="e">
    /// The change of a scroller in the tab content.
    /// </param>
    private void KeepAboveSnackbar(ScrollChangedEventArgs e)
    {
        if (_snackbarInset <= 0 || e.Source is not ScrollViewer scroller || !_pinnedToEnd.Contains(scroller))
        {
            return;
        }

        var end = Math.Max(0, scroller.Extent.Height - scroller.Viewport.Height);
        if (e.ExtentDelta.Y == 0 && e.ViewportDelta.Y == 0)
        {
            // Only the offset moved: the owner scrolled away from the end.
            if (scroller.Offset.Y < end - 1)
            {
                _pinnedToEnd.Remove(scroller);
            }

            return;
        }

        // Only a few corrections per message: a list whose estimated height shifts as it scrolls cannot keep the dispatcher busy.
        if (scroller.Offset.Y < end - 0.5 && _endCorrections < MaxEndCorrections)
        {
            _endCorrections++;
            scroller.Offset = scroller.Offset.WithY(end);
        }
    }

    private const int MaxEndCorrections = 8;

    private int _endCorrections;

    private void UpdateSnackbarSlot()
    {
        if (_snackbarHost is null)
        {
            return;
        }

        Dispatcher.UIThread.Post(UpdateSnackbarInset, DispatcherPriority.Loaded);

        // Over a sheet with a footer («3 трека · 8 мин · Очистить») the message stands above the footer, not on it.
        if (!_rowSheets.IsOpen && _sheets.Current is { Footer: { IsEffectivelyVisible: true } footer }
            && footer.TranslatePoint(default, this) is { } top && top.Y > 0)
        {
            _snackbarHost.SetSlot(Bounds.Height - top.Y);
            return;
        }

        // With the keyboard up it covers the tab bar and the mini player: the message stands above the keyboard, not under it.
        if (_insets.Keyboard > 0)
        {
            _snackbarHost.SetSlot(_insets.Keyboard);
            return;
        }

        var bar = _tabBar.IsVisible && !_wide ? TabBarHeight : 0;
        var mini = _miniSlot.IsVisible ? Math.Max(_miniSlot.Bounds.Height, MiniPlayerView.BaseHeight) : 0;
        _snackbarHost.SetSlot(bar, mini, _insets.SafeArea.Bottom);
    }

    private void OnNowPlayingChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(NowPlayingViewModel.IsLyricsOpen) || _model?.NowPlaying is not { } nowPlaying)
        {
            return;
        }

        if (!nowPlaying.IsLyricsOpen)
        {
            TransitionLyrics(false);
        }
    }

    private void SyncLyrics()
    {
        if (_lyrics is not null || _model is not { IsNowPlayingOpen: true, NowPlaying: { IsLyricsOpen: true, Lyrics: { } lyrics } } model || model.Surface != this)
        {
            return;
        }

        ShowLyrics(lyrics);
        TransitionLyrics(true);
        _finishLyrics?.Invoke();
    }

    private async void OnLyricsRequested()
    {
        if (_model?.NowPlaying is not { } nowPlaying)
        {
            return;
        }

        // Beside the cover the button shows the lyrics and hides them again.
        if (nowPlaying is { IsLyricsOpen: true, LyricsBeside: true })
        {
            nowPlaying.CloseLyrics();
            return;
        }

        try
        {
            var lyrics = await nowPlaying.OpenLyricsAsync(Clock, Ui.Service<IShareText>());

            // «Сейчас играет» may have closed while the file was read.
            if (lyrics is null || _model?.IsNowPlayingOpen != true)
            {
                if (lyrics is not null)
                {
                    nowPlaying.CloseLyrics();
                }

                return;
            }

            // Another activity may have come meanwhile: the page belongs over its player.
            if (_model.Surface != this)
            {
                (_model.Surface as ShellView)?.SyncLyrics();
                return;
            }

            ShowLyrics(lyrics);

            TransitionLyrics(true);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Ui.Service<ILoggerFactory>()?.CreateLogger<ShellView>().LogWarning(exception, "The lyrics page could not be opened.");
            if (_model?.IsNowPlayingOpen == true) _model.Snackbars?.Show(new(Strings.LibActionFailed));
        }
    }

    private void TransitionLyrics(bool opening)
    {
        _finishLyrics?.Invoke();
        if (_nowPlaying is not { } player || _lyrics is not { } lyrics) return;
        if (_model?.NowPlaying?.LyricsBeside == true)
        {
            if (opening) return;
            _finishLyrics = Leave;
            if (_model.IsNowPlayingOpen) Leave();
            else _lyricsCover = DispatcherTimer.RunOnce(Leave, MotionTimes.Long);
            return;
        }

        PlayerSheet?.Finish();
        player.IsVisible = true;
        _lyricsLayer.IsHitTestVisible = opening;
        _lyricsLayer.UpdateLayout();
        var duration = Ui.Animations ? MotionTimes.Medium : MotionTimes.Reduced;
        if (Ui.Animations && player.Cover.Bounds.Width > 0)
        {
            var image = _model?.NowPlaying?.Session.Cover;
            _lyricsFlight = new SharedElementTransition(_coverLayer, lyrics.Cover, player.Cover, player.CoverHost, image, image?.Retain());
            var spring = new SpringEasing(opening ? 1 : 0, opening ? 0 : 1, 0, duration);
            _lyricsFlight.Animate(duration, spring.Ease);
        }
        MotionTimes.Animate(_lyricsLayer, "Opacity", duration, opening ? 0 : 1, opening ? 1 : 0);
        if (!opening) (player.LyricsButton.IsVisible ? player.LyricsButton : player.MenuButton).Focus();
        _finishLyrics = Finish;
        _lyricsCover = DispatcherTimer.RunOnce(Finish, duration);

        void Finish()
        {
            _lyricsCover?.Dispose();
            _lyricsCover = null;
            _finishLyrics = null;
            _lyricsFlight?.Dispose();
            _lyricsFlight = null;
            MotionTimes.RestoreOpacity(_lyricsLayer);
            player.IsVisible = !opening;
            if (opening) return;
            HideLyricsPage();
        }

        void Leave()
        {
            _lyricsCover?.Dispose();
            _lyricsCover = null;
            _finishLyrics = null;
            player.ShowLyrics(null);
            _lyrics = null;
        }
    }

    private void HideLyricsPage()
    {
        _lyricsLayer.IsVisible = false;
        if (_lyricsLayer.Children.FirstOrDefault() is ThemeVariantScope scope) scope.Child = null;
        _lyrics = null;
    }

    // The window was made wide or narrow while the lyrics are open: they move into the player, or over it.
    private void RehostLyrics() => Dispatcher.UIThread.Post(MoveLyrics);

    // The size of the window is settled only after the layout that changed the player.
    private void MoveLyrics()
    {
        if (_lyrics is null || _model?.NowPlaying?.LyricsBeside == _wide) return;
        if (_model?.NowPlaying is not { IsLyricsOpen: true, Lyrics: { } lyrics }) return;
        _finishLyrics?.Invoke();
        _nowPlaying!.ShowLyrics(null);
        HideLyricsPage();
        _nowPlaying.IsVisible = true;
        ShowLyrics(lyrics);
        TransitionLyrics(true);
        _finishLyrics?.Invoke();
    }

    private void ShowLyrics(LyricsViewModel lyrics)
    {
        if (_model?.NowPlaying is not { } nowPlaying || _lyricsLayer.Children.FirstOrDefault() is not ThemeVariantScope scope)
        {
            return;
        }

        _finishLyrics?.Invoke();
        nowPlaying.LyricsBeside = _nowPlaying is not null && _wide;
        if (nowPlaying.LyricsBeside)
        {
            _lyrics = new LyricsView(lyrics, nowPlaying.CloseLyrics, beside: true) { Sheets = _sheets, Snackbars = _model?.Snackbars };
            _nowPlaying!.ShowLyrics(_lyrics);
            return;
        }

        _lyrics = new LyricsView(lyrics, nowPlaying.CloseLyrics) { Sheets = _sheets, Snackbars = _model?.Snackbars };
        _lyrics.SetInsets(_insets.SafeArea);
        scope.Child = _lyrics;
        _lyricsLayer.IsVisible = true;
    }

    /// <summary>
    /// Opens a sheet of «Сейчас играет» or the sheet «О треке» another menu asked for.
    /// </summary>
    /// <param name="layer">
    /// Which one.
    /// </param>
    /// <param name="trackId">
    /// The track.
    /// </param>
    private async void ShowLayer(NowPlayingLayer layer, long? trackId)
    {
        if (_model?.NowPlaying is not { } nowPlaying)
        {
            return;
        }

        var request = ++_layerRequest;
        var before = _sheets.Current;
        switch (layer)
        {
            case NowPlayingLayer.Queue:
            {
                var list = new QueueSheetView(nowPlaying.Queue);
                list.RowMenuRequested += (row, source) => ShowQueueRowMenu(nowPlaying, row, source);
                _sheets.Show(PlayerSheets.Queue(nowPlaying.Queue, _sheets, list), _nowPlaying?.FindControl<Button>("QueueButton"));
                break;
            }

            case NowPlayingLayer.Timer:
                _sheets.Show(PlayerSheets.Timer(nowPlaying, _sheets));
                break;
            case NowPlayingLayer.Output when nowPlaying.Remote is { } remote:
                var devices = await remote.DevicesAsync();
                if (request == _layerRequest && _model?.Surface == this && (_sheets.Current is null || _sheets.Current == before))
                    _sheets.Show(PlayerSheets.Output(nowPlaying, remote, devices, _sheets));
                break;
            case NowPlayingLayer.About when trackId is { } id:
                try
                {
                    // The control that asked for the sheet (the format button, the button of the menu that held «Подробнее о треке»)
                    // gets the focus back when the sheet closes; it is taken before the sheet's data is read.
                    var invoker = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() as Avalonia.Input.InputElement
                        ?? (_model?.IsNowPlayingOpen == true ? _nowPlaying?.FindControl<Button>("FormatButton") : null);
                    var info = await nowPlaying.LoadTrackInfoAsync(id);

                    // Another layer or sheet opened while the file was read, or the activity was recreated: this one comes too late.
                    if (request != _layerRequest || _model?.Surface != this || _sheets.Current is { } current && current != before) return;
                    var sheet = PlayerSheets.About(info, nowPlaying.SourceLauncher, nowPlaying.SheetActions, _sheets);
                    if (Ui.Service<Core.Library.LibraryEvents>() is { } events)
                    {
                        // The analysis of the file may finish while the sheet is open: the sheet shows the new facts in place.
                        int revision = 0;
                        void Changed(IReadOnlyList<long> tracks, bool measurements)
                        {
                            if (!tracks.Contains(id)) return;
                            var wanted = Interlocked.Increment(ref revision);
                            Avalonia.Threading.Dispatcher.UIThread.Post(async () =>
                            {
                                if (_sheets.Current != sheet) return;
                                try
                                {
                                    var updated = await nowPlaying.LoadTrackInfoAsync(id);
                                    if (_sheets.Current != sheet || wanted != Volatile.Read(ref revision)) return;
                                    ((PlayerSheets.AboutBody)sheet.Body.Content!).Update(updated);
                                }
                                catch (Exception ex) when (ex is not OutOfMemoryException)
                                {
                                    Ui.Service<ILoggerFactory>()?.CreateLogger<ShellView>().LogWarning(ex, "Track details refresh failed.");
                                }
                            });
                        }
                        void SoundChanged(IReadOnlyList<long> tracks) => Changed(tracks, false);
                        ViewLifetime.While(sheet, () =>
                        {
                            events.AnalysisChanged += Changed;
                            events.SoundChanged += SoundChanged;
                        }, () =>
                        {
                            events.AnalysisChanged -= Changed;
                            events.SoundChanged -= SoundChanged;
                        });
                    }

                    _sheets.Show(sheet, invoker);
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    Ui.Service<ILoggerFactory>()?.CreateLogger<ShellView>().LogWarning(exception, "The track info sheet could not be opened.");
                    if (request == _layerRequest) _model?.Snackbars?.Show(new(Strings.LibActionFailed));
                }

                break;
        }
    }

    private void ShowQueueRowMenu(NowPlayingViewModel nowPlaying, QueueRow row, Control source)
    {
        if (row is { IsNetwork: true, Entry: { } entry } && nowPlaying.Queue.Network is { } network)
        {
            network.Try(async () => ShowQueueRowMenu(nowPlaying, row, source, await network.MenuAsync(_rowSheets, entry.TrackId, Core.Playback.PlaybackSurfaces.QueueManual, source)));
            return;
        }

        ShowQueueRowMenu(nowPlaying, row, source, []);
    }

    private void ShowQueueRowMenu(NowPlayingViewModel nowPlaying, QueueRow row, Control source, IEnumerable<IEnumerable<MenuAction>> more)
    {
        var queue = nowPlaying.Queue;
        // The action menu of the design system: the track as its header, one row per action; the edge items are hidden.
        if (_model?.Snackbars is not { } snackbars)
        {
            return;
        }

        var actions = new[]
        {
            new MenuAction(ShellTexts.Remove, Icons.Remove, () => { queue.Remove(row); return null; }),
            new MenuAction(ShellTexts.MoveUp, Icons.KeyboardArrowUp, () => { queue.MoveUp(row); return null; }, row.CanMoveUp),
            new MenuAction(ShellTexts.MoveDown, Icons.KeyboardArrowDown, () => { queue.MoveDown(row); return null; }, row.CanMoveDown),
            new MenuAction(RecommendationTexts.WhyTitle, Icons.Info, () =>
            {
                nowPlaying.ShowWhy(_rowSheets, row.Entry!, source);
                return null;
            }, row.HasReason && nowPlaying.Recommendations is not null),
        };
        var sheet = ActionMenu.Create(row.Text, row.Secondary ?? string.Empty, null, [actions, .. more], _rowSheets, snackbars, row.Placeholder,
            art => Search.NetworkThumbnail.Bind(art, queue.Covers, row.Cover));
        sheet.Name = "QueueRowActions";
        var names = new Dictionary<string, string>
        {
            [ShellTexts.Remove] = "QueueRemove", [ShellTexts.MoveUp] = "QueueMoveUp", [ShellTexts.MoveDown] = "QueueMoveDown",
        };
        foreach (var button in sheet.GetLogicalDescendants().OfType<Button>())
        {
            if (AutomationProperties.GetName(button) is { } label && names.TryGetValue(label, out var name))
            {
                button.Name = name;
            }
        }

        LastQueueRowMenu = sheet;
        _rowSheets.Show(sheet, source);
    }

    /// <summary>
    /// Gets the open menu of a queue row, for tests.
    /// </summary>
    internal BottomSheet? LastQueueRowMenu { get; private set; }

    /// <summary>
    /// Gets whether the menu of a queue row is open.
    /// </summary>
    internal bool IsQueueRowMenuOpen => _rowSheets.IsOpen;

    private void OnImportSheetChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ImportSheetViewModel.IsOpen)) SyncImportSheet();
    }

    private void SyncImportSheet()
    {
        if (_model is not { ImportStatus.Sheet: { } sheet } model)
        {
            return;
        }

        if (!sheet.IsOpen)
        {
            // Only the sheet of the import is closed here, not whatever sheet happens to be on top.
            if (_importBottomSheet is not null)
            {
                _importBottomSheet = null;
                _sheets.TryCloseTop();
            }

            return;
        }

        // Beside a recreated activity the old shell may still listen; only the shell in use shows the sheet.
        if (_importBottomSheet is not null || model.Surface != this)
        {
            return;
        }

        var header = PlayerSheets.Header(sheet.Title);
        var clear = new Button { Name = "ClearButton", Content = sheet.ClearText, Command = sheet.ClearCommand, HorizontalAlignment = HorizontalAlignment.Stretch };
        clear.Classes.Add("secondary");
        AutomationProperties.SetName(clear, sheet.ClearText);
        var view = new BottomSheet(header, new ImportSheetView { DataContext = sheet }, clear);
        view.DismissRequested += sheet.Close;
        _importBottomSheet = view;
        _sheets.Show(view, _importStatus);
    }

    private void OnCarChanged(object? sender, PropertyChangedEventArgs args) => UpdateCarMode();

    private void UpdateCarMode()
    {
        if (_model is not { CarMode: { } mode } model || model.Surface != this) return;
        var controller = mode.Controller;
        controller.SetVisible(!model.IsInBackground && !model.IsContentCovered);
        var question = controller.Question;
        if (_carQuestion is not null && _questionId != question?.Id)
        {
            _carQuestion = null;
            _sheets.TryCloseTop();
        }

        var open = controller.IsOpen && !model.IsContentCovered;
        if (_carLayer.IsVisible != open)
        {
            if (open)
            {
                _carReturnFocus = _topLevel?.FocusManager?.GetFocusedElement() as Control;
                if (IsKeyboardOpen) HideKeyboard();
            }
            _carLayer.IsVisible = open;
            _rowSheets.IsVisible = !open;
            // Row watchers sample effective visibility when the shell announces the transition.
            model.IsCarModeOpen = open;
            if (open)
            {
                model.NowPlaying?.CloseLyrics();
                model.CloseNowPlaying();
                FinishTransitions();
                var view = new CarModeView(mode);
                _carLayer.Child = view;
                view.FocusInitial();
            }
            else
            {
                _carLayer.Child = null;
                RestoreCarFocus(model.SelectedTab);
                _carReturnFocus = null;
            }
        }

        if (question is null || _sheets.IsOpen || _rowSheets.IsOpen) return;

        _questionId = question.Id;
        var title = new SheetTitle(Ui.Text(CarModeTexts.Question, "Title2"), Ui.Text(question.Name, "Body", 2),
            $"{CarModeTexts.Question} {question.Name}");
        var choices = new StackPanel();
        choices.Children.Add(Ui.SheetRow(CarModeTexts.Yes, () => _ = controller.AnswerAsync(question, true)));
        choices.Children.Add(Ui.SheetRow(CarModeTexts.No, () => _ = controller.AnswerAsync(question, false)));
        _carQuestion = new BottomSheet(title, choices) { Name = "CarQuestion" };
        _sheets.Show(_carQuestion);
    }

    private void RestoreCarFocus(TabViewModel tab)
    {
        if (_carReturnFocus is { IsEffectivelyVisible: true } previous && previous.IsAttachedToVisualTree() && previous.Focus()) return;
        if ((_rowSheets.Current ?? _sheets.Current)?.Header.Focus() == true) return;
        if (_tabBar.IsEffectivelyVisible && _tabButtonsById[tab].Focus()) return;
        // A full-screen page hides the tab bar and may have replaced the original control.
        foreach (var button in _rowSheets.GetVisualDescendants().OfType<Button>())
            if (button.IsEffectivelyVisible && button.Focus()) return;
    }

    /// <summary>
    /// A sheet closed by a touch on the shade or by the swipe: the import sheet's view model must not go on believing it is open.
    /// </summary>
    /// <param name="closed">
    /// The sheet.
    /// </param>
    private void OnSheetClosed(BottomSheet closed)
    {
        if (ReferenceEquals(closed, _carQuestion))
        {
            _carQuestion = null;
            _model?.CarMode?.Controller.Exit();
        }
        else if (_model?.CarMode?.Controller.Question is not null)
            Dispatcher.UIThread.Post(UpdateCarMode);
        if (ReferenceEquals(closed, _importBottomSheet))
        {
            _importBottomSheet = null;
            _model?.ImportStatus?.Sheet.Close();
        }
    }
}
