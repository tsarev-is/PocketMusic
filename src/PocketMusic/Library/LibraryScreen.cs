using System.ComponentModel;
using System.Diagnostics;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.Styling;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Input;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Artwork;
using PocketMusic.Core.Library.Ui;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Text;
using PocketMusic.DesignSystem;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Player;
using PocketMusic.Resources;
using PocketMusic.Search;
using PocketMusic.Shell;

namespace PocketMusic.Library;

public sealed partial class LibraryScreen : Grid
{
    private readonly LibraryScreenModel model;
    private readonly LibraryActions actions;
    private readonly LibraryListOptions options;
    private readonly Discography.DiscographyPages? discographyPages;
    private Discography.DiscographyViewModel? discography;
    private Discography.DiscographySection? discographySection;
    private Control? artistSongs;
    private const int MostWholeRows = 80;
    private const int RecentAlbums = 50;
    // The pictures of the rows that left last: two or three screens of albums, under eight megabytes.
    private const int SpareCovers = 64;
    private ITemplate<Panel?>? wholePanel;
    private bool? hasArtistDiscography;
    private Task pendingListState = Task.CompletedTask;
    private readonly StackPanel top = new() { Spacing = 4 };
    private ScrollViewer? listScroller;
    private TextBlock? pageHeading;
    private Button? letterButton;
    private long scrollRevision;
    private long lastScroll;
    private TextBlock title = Ui.Text("", "Title1", 2);
    private readonly Grid tools = new() { Margin = new(16, 0), ColumnSpacing = 4 };
    private RootHeader? rootHeader;
    private readonly Grid viewport = new();
    private readonly LibraryListBox list;
    private readonly SharedCovers rowCovers;
    private readonly ContentControl bottom = new();
    private readonly SearchField query = new("ListQuery", Strings.LibListSearch);
    private readonly DispatcherTimer refreshTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private bool attached;
    private int generation;
    private int scheduled;
    private int loadsRunning;
    private int listStateWaits;
    private int layoutColumns;
    private static readonly StyledProperty<double> FontScaleProperty = AvaloniaProperty.Register<LibraryScreen, double>("FontScale", 1);
    private IReadOnlyList<(string Type, int Count)> artistTypes = [];
    private IDisposable? mode;
    private TabStack? navigation;
    private IDisposable? smartWatch;
    private ListTotals totals = new(0, 0);
    private LibraryListSource? main;
    private ListRow? owner;
    private IReadOnlyDictionary<string, int> buckets = new Dictionary<string, int>();
    private HashSet<long> existing = [];
    private int firstRow;
    private int discs;
    private AlphabetScrubber? scrubber;
    private bool firstImportLoad = true;
    private readonly PointerInteraction listInteraction;
    private bool refreshOnRelease;
    private readonly RecentAlbumOrder recentOrder = new();
    private int Columns => AdaptiveGrid.Columns(Math.Max(320, Bounds.Width), GetValue(FontScaleProperty));
    internal LibraryScreenModel Model => model;

    /// <summary>
    /// How many reads of the catalogue have ended, also those put off for a moving finger (tests wait for an attempt, not for a time).
    /// </summary>
    internal int LoadsFinished { get; private set; }

    /// <summary>
    /// Whether no read of the catalogue runs, none is scheduled or waits for its timer, and no edit of a playlist is being written.
    /// </summary>
    internal bool Quiet => Volatile.Read(ref scheduled) == 0 && !refreshTimer.IsEnabled && !refreshOnRelease && loadsRunning == 0 && metadataWrites == 0;

    /// <summary>
    /// Whether a read waits for the saved list state (sort, view) that is still being written.
    /// </summary>
    internal bool WaitingForListState => listStateWaits > 0;

    /// <summary>
    /// Holds a read that has started open until the task it returns completes (tests that move the list during a read).
    /// </summary>
    internal Func<Task>? ReadGate { get; set; }

    public LibraryScreen(LibraryScreenModel model, Discography.DiscographyPages? discographyPages = null)
    {
        this.Role(FontScaleProperty, "Font.Scale");
        this.model = model;
        this.discographyPages = discographyPages;
        actions = model.Actions;
        if (model.Target is PlaylistRef && actions.Recommendations is { } recommendations)
            rowWatcher = new Recommendations.RowWatcher(this, model, () => actions.Shell, actions.Time, RowsOnScreen, shown =>
            {
                if (owner is { } list && model.Generated)
                    recommendations.Run(() => recommendations.Exposures.ShownAsync(list.Id, shown));
            });
        options = new(model, Change);
        ViewLifetime.While(this, () => model.SectionRequested += OnSectionRequested, () => model.SectionRequested -= OnSectionRequested);
        DataContext = model;
        RowDefinitions = new("Auto,*,Auto");
        list = new LibraryListBox(this) { Name = "LibraryList" };
        listInteraction = new(list);
        listInteraction.Ended += () =>
        {
            if (!refreshOnRelease) return;
            refreshOnRelease = false;
            RefreshCatalogue();
        };
        rowCovers = new(list, cover => ReadCover(cover, ThumbnailSizes.Small), SpareCovers);
        // Prepare one newly visible row at a time. A half-viewport buffer realizes rows in bursts.
        list.ItemsPanel = new FuncTemplate<Panel?>(() => new RecyclingRowsPanel());
        list.Background = Brushes.Transparent;
        list.BorderThickness = new(0);
        list.Padding = new(0);
        list.TemplateApplied += (_, e) =>
        {
            listScroller = e.NameScope.Find<ScrollViewer>("PART_ScrollViewer");
        };
        AutomationProperties.SetHeadingLevel(title, 1);
        this.Place(top, 0);
        this.Place(viewport, 0, 1);
        this.Place(bottom, 0, 2);
        viewport.Children.Add(list);
        AttachRangeSelection();
        AttachScrollDiagnostics();
        list.AddHandler(ScrollViewer.ScrollChangedEvent, (_, e) =>
        {
            if (e.Source is not ScrollViewer scroll || scroll != listScroller) return;
            UpdateTitle(scroll);
            if (e.OffsetDelta.Y != 0) WatchRows();
            if (e.OffsetDelta.Y != 0 && scroll.Extent.Height > scroll.Viewport.Height)
            {
                scrollRevision++;
                lastScroll = Stopwatch.GetTimestamp();
#if DEBUG
                RecordScrollInterval(lastScroll);
#endif
            }
        });
        query.Box.FocusOnOpen(when: () => model.Searching);
        query.Submitted += () => actions.Shell?.Surface?.HideKeyboard();
        query.Box.TextChanged += (_, _) =>
        {
            if (model.Query == (query.Box.Text ?? "")) return;
            model.Query = query.Box.Text ?? "";
            if (model.Selecting) model.Selection.Clear();
            Reload();
        };
        refreshTimer.Tick += (_, _) => { refreshTimer.Stop(); RefreshCatalogue(); };
        AttachedToVisualTree += (_, _) =>
        {
            attached = true;
            actions.Changes.Changed += OnLibrary;
            actions.Playlists.Changed += PlaylistChanged;
            actions.Favorites.Changed += OnFavorites;
            actions.Changed += Schedule;
            albumOffers = model.Target is AlbumRef ? Ui.Service<Core.Library.Health.AlbumQualityOffers>() : null;
            if (albumOffers != null) albumOffers.Changed += Schedule;
            model.ScrollRequested += ScrollToTop;
            if (actions.Shell is { } shell)
            {
                shell.PropertyChanged += OnShell;
                navigation = shell.Tabs.FirstOrDefault(tab => tab.Stack.Top.ViewModel == model)?.Stack;
                if (navigation != null) navigation.Changed += OnFolderNavigation;
                shell.ScanStatus.PropertyChanged += OnScanStatus;
            }
            BuildTop();
            Reload();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            var anchor = Anchor();
            model.AnchorId = anchor is { } at ? model.RowId(at.Row) : null;
            model.AnchorSpec = anchor?.Spec;
            smartWatch?.Dispose();
            smartWatch = null;
            attached = false;
            generation++;
            refreshTimer.Stop();
            refreshOnRelease = false;
            actions.Changes.Changed -= OnLibrary;
            actions.Playlists.Changed -= PlaylistChanged;
            actions.Favorites.Changed -= OnFavorites;
            actions.Changed -= Schedule;
            if (albumOffers != null) albumOffers.Changed -= Schedule;
            model.ScrollRequested -= ScrollToTop;
            if (actions.Shell is { } shell)
            {
                shell.PropertyChanged -= OnShell;
                shell.ScanStatus.PropertyChanged -= OnScanStatus;
            }
            if (navigation != null) navigation.Changed -= OnFolderNavigation;
            navigation = null;
            mode?.Dispose();
            mode = null;
        };
        SizeChanged += (_, _) =>
        {
            if (layoutColumns != Columns && main != null && model.MakeSpec().Section == Section.Albums) Schedule();
        };
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == FontScaleProperty && attached) Schedule();
    }

    // The better copies of albums, while the page of an album is in the tree.
    private Core.Library.Health.AlbumQualityOffers? albumOffers;

    private void PlaylistChanged() { if (metadataWrites == 0) Schedule(); }
    private void OnLibrary(object? sender, LibraryChange e) { if (!model.Smart) Schedule(); }
    private void OnFavorites(object? sender, EventArgs e) { if (!model.Smart) Schedule(); }
    private PocketMusic.Views.ScanStatusStripView? strip;

    private void OnScanStatus(object? sender, PropertyChangedEventArgs e)
    {
        if (strip == null || actions.Shell == null || e.PropertyName != nameof(ViewModels.ScanStatusStripViewModel.IsVisible)) return;
        if (!actions.Shell.ScanStatus.IsVisible && model.Overview) Schedule();
        // The strip pushes the list down and the page moves it back, which takes a layout of its own.
        Ui.AtRest(top, ShowScanStatus);
    }

    private void ShowScanStatus()
    {
        if (strip == null || actions.Shell == null || strip.IsVisible == actions.Shell.ScanStatus.IsVisible) return;
        var scroll = listScroller;
        var before = list.TranslatePoint(default, this);
        strip.IsVisible = actions.Shell.ScanStatus.IsVisible;
        UpdateLayout();
        if (before is { } previous && list.TranslatePoint(default, this) is { } after && scroll?.Offset.Y > 0)
            scroll.Offset = new(scroll.Offset.X, scroll.Offset.Y + after.Y - previous.Y);
    }

    private void OnShell(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ShellViewModel.SelectedTab) or nameof(ShellViewModel.IsNowPlayingOpen))
            RegisterMode();
    }
    private void ScrollToTop() => list.ScrollIntoView(0);
    // What the finger holds is not changed under it. A touch that asked for the refresh itself gets it as soon as it ends.
    private void RefreshLater()
    {
        if (listInteraction.IsActive) refreshOnRelease = true;
        else Schedule();
    }

    private void Schedule()
    {
        // Counted from the call (often on the writer's thread) until the timer runs, so that Quiet has no gap while the post is queued.
        Interlocked.Increment(ref scheduled);
        Dispatcher.UIThread.Post(() =>
        {
            if (attached && !refreshTimer.IsEnabled) refreshTimer.Start();
            Interlocked.Decrement(ref scheduled);
        });
    }

    // While a folder slides into view, Back belongs to the folder, even if the root is still attached.
    private void OnFolderNavigation(StackChange change)
    {
        if (change.From.ViewModel is LibraryScreenModel { Target: PlaylistFolderRef } ||
            change.To.ViewModel is LibraryScreenModel { Target: PlaylistFolderRef })
            RegisterMode();
    }

    private void RegisterMode()
    {
        mode?.Dispose();
        mode = null;
        if (actions.Shell is not { } shell || shell.IsNowPlayingOpen || shell.SelectedTab.Stack.Top.ViewModel != model) return;
        if (discography?.Selecting == true)
            mode = shell.Modes.Enter(discography.ExitSelection);
        else if (model.Editing || model.Searching || (model.Selecting && model.Target is not AddTracksRef) || model.RootSection != null)
            mode = shell.Modes.Enter(ExitMode);
    }

    private void ExitMode()
    {
        if (model.Selecting && model.Target is not AddTracksRef) { model.Selecting = false; model.Selection.Clear(); }
        else if (model.Editing) { FinishEdit(); return; }
        else if (model.Searching) { model.Searching = false; model.Query = ""; query.SetText(""); }
        else { Select(null); return; }
        BuildTop();
        Reload();
    }

    private void OnSectionRequested(Section section)
    {
        if (model.RootSection != section)
            Select(section);
    }

    private void Select(Section? section)
    {
        model.RootSection = model.RootSection == section ? null : section;
        model.State = null;
        model.Searching = model.Selecting = false;
        model.Selection.Clear();
        model.Query = "";
        query.SetText("");
        model.AnchorId = null;
        BuildTop();
        Reload();
    }

    private void TrackHeading(TextBlock heading)
    {
        heading.AttachedToVisualTree += (_, _) => pageHeading = heading;
        heading.DetachedFromVisualTree += (_, _) => { if (pageHeading == heading) pageHeading = null; };
    }

    private void UpdateTitle(ScrollViewer? scroll)
    {
        double offset = scroll?.Offset.Y ?? 0;
        bool compact = offset >= 32;
        title.Classes.Set("TextTitle1", !compact);
        title.Classes.Set("TextHeadline", compact);
        if (model.Target is ArtistRef or AlbumRef || model.Target is PlaylistRef && !model.Editing)
        {
            // Show the toolbar title once the large heading has scrolled past the viewport.
            bool headingVisible = scroll != null && pageHeading is { } heading &&
                heading.TranslatePoint(new Point(0, heading.Bounds.Height), scroll) is { Y: > 0 };
            title.IsVisible = owner != null && offset > 0 && !headingVisible;
        }
    }

    private void BuildTop()
    {
        top.Children.Clear();
        if (model.Target == null)
        {
            rootHeader ??= new RootHeader(Strings.LibLibrary, "LibraryTitle", RootButtons());
            title = rootHeader.Title;
            top.Children.Add(rootHeader);
        }
        else
        {
            var header = new Grid { MinHeight = 48, ColumnDefinitions = new("Auto,*,Auto,Auto"), Margin = new(4, 8, 4, 0) };
            header.Place(Ui.IconButton(Icons.ArrowBack, Strings.LibBack, () => actions.Shell?.HandleBack()), 0);
            title = Ui.Text("", "Title1", 2);
            AutomationProperties.SetHeadingLevel(title, 1);
            title.Text = model.Target switch
            {
                RecentlyAddedRef => Strings.LibRecentlyAdded,
                RecentlyPlayedRef => Strings.LibSectionHistory,
                AddTracksRef => Strings.LibAddTracks,
                FavoritesRef => Strings.LibFavorites,
                GenreRef genre => genre.Genre,
                PlaylistFolderRef folder => folder.Name,
                _ => owner?.Title ?? "",
            };
            header.Place(title, 1);
            if (model.Editing)
                header.Place(Ui.Button(Strings.LibDone, FinishEdit), 2);
            else
            {
                if (model.Target is not AddTracksRef) header.Place(SearchButton(), 2);
                if (owner != null) header.Place(Ui.IconButton(Icons.MoreVert, Strings.LibMore, ShowMore), 3);
                else if (SelectsFromHeader && !model.Selecting) header.Place(Ui.IconButton(Icons.CheckCircle, Strings.LibSelect, () => SelectRows()), 3);
            }
            top.Children.Add(header);
        }
        UpdateTitle(listScroller);
        if (model.Target == null)
        {
            if (actions.Shell is { } shell)
            {
                strip = new PocketMusic.Views.ScanStatusStripView { DataContext = shell.ScanStatus, IsVisible = shell.ScanStatus.IsVisible };
                top.Children.Add(strip);
            }
            var sections = new[] { Section.Playlists, Section.Artists, Section.Albums, Section.Tracks, Section.Folders };
            var chips = sections.Select(section => (Control)Chip(LibraryLabels.Section(section), section == model.RootSection, () => Select(section))).ToList();
            // Keep the last two sections visible at the end of the strip even with large type.
            if (actions.CanOpen(new Podcasts.PodcastsRef()))
                chips.Insert(chips.Count - 1, Chip(Strings.Library_Podcasts, false, () =>
                {
                    actions.Open(new Podcasts.PodcastsRef());
                    BuildTop();
                }));
            // «Радио» is a page of its own: its chip opens it and stays unselected here.
            if (actions.CanOpen(new InternetRadio.RadioRef()))
                chips.Add(Chip(Texts.RadioTexts.Section, false, () =>
                {
                    actions.Open(new InternetRadio.RadioRef());
                    BuildTop();
                }));
            top.Children.Add(Chips(chips));
        }
        if (model.Target is FavoritesRef)
            top.Children.Add(Chips(new[] { false, true }.Select(albums => Chip(albums ? Strings.LibSectionAlbums : Strings.LibSectionTracks, model.FavoriteAlbums == albums, () =>
            {
                model.FavoriteAlbums = albums; model.State = null; model.Selection.Clear(); BuildTop(); Reload();
            }))));
        if (!model.Overview)
        {
            top.Children.Add(tools);
            BuildTools();
            if (model.Searching || model.Target is AddTracksRef)
            {
                query.SetText(model.Query);
                top.Children.Add(query);
            }
        }
        RegisterMode();
    }

    private StackPanel RootButtons()
    {
        // On a computer the menu would hold nothing but the ways to add music: they stand on the page under their own name.
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Children = { HostFeatures.Current.IsPhone ? Ui.IconButton(Icons.MoreVert, Strings.LibMore, ShowMore) : AddMusic() } };
        if (actions.Shell is { Downloads: { } downloads } shell)
            buttons.Children.Insert(0, new Downloads.DownloadsButton(downloads, shell.Navigator));
        return buttons;
    }

    private Button AddMusic()
    {
        var add = Ui.Button(Strings.LibAddMusic, ShowMore, "chip");
        add.Name = "LibraryAddMusic";
        add.VerticalAlignment = VerticalAlignment.Center;
        add.IsVisible = actions.Shell?.ImportEntry is not null;
        ToolTip.SetTip(add, Strings.LibAddMusicHint);
        return add;
    }

    private static ChipStrip Chips(IEnumerable<Control> choices)
    {
        var strip = new ChipStrip(choices);
        var row = (StackPanel)strip.Content!;
        row.Margin = new(16, 0);
        if (row.Children.OfType<Chip>().FirstOrDefault(chip => chip.Selected) is { } selected)
        {
            void RevealSelection(object? sender, EventArgs args)
            {
                if (strip.Viewport.Width <= 0 || selected.Bounds.Width <= 0) return;
                strip.LayoutUpdated -= RevealSelection;
                var left = row.Margin.Left + selected.Bounds.Left;
                var right = left + selected.Bounds.Width + row.Margin.Right;
                var offset = Math.Max(0, Math.Min(left, right - strip.Viewport.Width));
                strip.Offset = new Vector(offset, 0);
            }
            strip.LayoutUpdated += RevealSelection;
        }
        return strip;
    }

    private static Chip Chip(string label, bool selected, Action click)
    {
        var chip = new Chip(label, selected);
        chip.SelectionChanged += _ => click();
        return chip;
    }

    private Button SearchButton() => Ui.IconButton(Icons.Search, Strings.LibListSearch, () =>
    {
        model.Searching = true;
        BuildTop();
    });

    private void SelectRows(long? first = null)
    {
        model.Selecting = true;
        if (first is long id) model.Selection.Include(id);
        BuildTop();
        Reload();
    }

    private void ShowMore()
    {
        if (model.Target == null && actions.Shell?.ImportEntry is { } entry)
        {
            List<(string, Action)> choices = [(Strings.LibAddFiles, () => entry.AddFilesCommand.Execute(null))];
            choices.Add(HostFeatures.Current.IsPhone
                ? (Strings.LibFindMusic, () => entry.FindMusicCommand.Execute(null))
                : (Strings.LibAddFolder, () => entry.AddFolderCommand.Execute(null)));
            actions.Choices(HostFeatures.Current.IsPhone ? Strings.LibLibrary : Strings.LibAddMusic, choices);
        }
        else if (owner != null)
        {
            var extra = new List<MenuAction>();
            if ((model.Target is AlbumRef or ArtistRef or FavoritesRef || model.Target is PlaylistRef && !ShowPlaylistTools(totals.Count, model.MakeSpec())) && owner.Status != "hidden")
                extra.Add(new(Strings.LibSelect, Icons.CheckCircle, () => { SelectRows(); return null; }));
            if (model.Target is ArtistRef)
                extra.Add(new(Strings.LibSort, Icons.Sort, () => { options.ShowSort(); return null; }));
            actions.Run(() => actions.MenuAsync(owner, model, extra: extra));
        }
    }

    // A short playlist fits on screen. Keep the reset button if filters made it short.
    private static bool ShowPlaylistTools(int count, ListSpec spec) => count > 5 || spec.State.Active.Count > 0;

    private Grid PlaylistTools(ListSpec spec)
    {
        var line = new Grid { ColumnDefinitions = new("Auto,Auto,*,Auto"), ColumnSpacing = 4 };
        var count = spec.State.Active.Count;
        var label = count == 0 ? Strings.Filters : string.Format(Strings.FilterCount, count);
        line.Place(Ui.Button(label, () => actions.Run(options.ShowFilters), "chip"), 0);
        if (count > 0) line.Place(Ui.IconButton(Icons.Close, Strings.Reset, () => Change(spec.State with { Filters = new() })), 1);
        line.Place(Ui.IconButton(Icons.CheckCircle, Strings.LibSelect, () => SelectRows()), 3);
        return line;
    }

    // These pages have no sorting and no filters: the choice of rows stands beside the search, not alone in a line of its own.
    private bool SelectsFromHeader => model.Target is RecentlyAddedRef or RecentlyPlayedRef;

    private void BuildTools()
    {
        tools.Children.Clear();
        tools.ColumnDefinitions.Clear();
        letterButton = null;
        var spec = model.MakeSpec();
        void Add(Control control, bool fill = false)
        {
            tools.ColumnDefinitions.Add(new ColumnDefinition(fill ? GridLength.Star : GridLength.Auto));
            tools.Place(control, tools.Children.Count);
        }
        if (model.Selecting)
        {
            if (model.Target is not AddTracksRef) Add(Ui.Button(Strings.LibSelectAll, () => { model.Selection.SelectAll(); Reload(); }));
        }
        else if (model.Target is not PlaylistRef)
        {
            if (model.Target is null or PlaylistFolderRef && spec.Section != Section.Folders)
            {
                var label = string.Format(Strings.LibCurrentSort, LibraryLabels.Sort(spec.State.Sort));
                var sort = new ChoiceChip(label, options.ShowSort, "Subhead");
                sort.MinWidth = 0;
                sort.HorizontalContentAlignment = HorizontalAlignment.Stretch;
                Add(sort, true);
            }
            if (model.Target == null && spec.Section is Section.Albums or Section.Tracks)
            {
                var n = spec.State.Active.Count;
                var label = n == 0 ? Strings.Filters : string.Format(Strings.FilterCount, n);
                if (GetValue(FontScaleProperty) < 1.5 && (buckets.Count == 0 || Bounds.Width >= 400) && n == 0)
                    Add(Ui.Button(label, () => actions.Run(options.ShowFilters), "chip"));
                else
                    Add(Ui.IconButton(Icons.FilterList, label, () => actions.Run(options.ShowFilters)));
                if (n > 0) Add(Ui.IconButton(Icons.Close, Strings.Reset, () => Change(spec.State with { Filters = new() })));
            }
            if (model.RootSection == Section.Albums)
                Add(Ui.IconButton(Icons.Album, Strings.LibView, () => Change(spec.State with { Grid = !spec.State.Grid })));
            if (spec.Section is Section.Albums or Section.Tracks && model.Target is not (AlbumRef or ArtistRef or FavoritesRef) && !SelectsFromHeader)
                Add(Ui.IconButton(Icons.CheckCircle, Strings.LibSelect, () => SelectRows()));
            letterButton = Ui.IconButton(Icons.Sort, Strings.LibGoToLetter, () =>
                actions.Choices(Strings.LibGoToLetter, buckets.Select(pair => (pair.Key, (Action)(() => Jump(pair.Value))))));
            letterButton.IsVisible = buckets.Count > 0;
            Add(letterButton);
            if (model.Target == null) Add(SearchButton());
        }
        tools.IsVisible = tools.Children.Any(child => child.IsVisible);
    }

    private void Jump(int index)
    {
        var spec = model.MakeSpec();
        var columns = !model.Selecting && spec.Section == Section.Albums && spec.State.Grid ? Columns : 1;
        var position = firstRow + index / columns;
        list.ScrollIntoView(position);
        list.UpdateLayout();
        if (list.ContainerFromIndex(position) is { } item && list.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault() is { } scroll
            && item.TranslatePoint(default, scroll) is { } point) scroll.Offset = new(scroll.Offset.X, scroll.Offset.Y + point.Y);
    }

    private void Change(ListState state)
    {
        model.State = state;
        var key = model.Key;
        pendingListState = actions.RunAsync(() => actions.States.SaveAsync(key, state));
        BuildTools(); Reload();
    }

    internal void RefreshCatalogue() => Reload(preserve: true);

    private void Reload(bool preserve = false)
    {
        if (!attached) return;
        var version = ++generation;
        loadsRunning++;
        actions.Run(async () =>
        {
            try { await LoadAsync(version, preserve); }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                if (version != generation) return;
                actions.LogListFailure(e);
                ShowError();
            }
            finally
            {
                loadsRunning--;
                LoadsFinished++;
            }
        });
    }

    private void ShowError()
    {
        var items = new PagedItems();
        items.Add(new EmptyState(Icons.Error, Strings.LibListFailed, "", Strings.Retry, new RelayCommand(() => Reload())));
        list.ItemsSource = items;
    }

    private async Task LoadAsync(int version, bool preserve)
    {
        long initialRevision = scrollRevision;
        var initialOffset = listScroller?.Offset;
        if (preserve && (listInteraction.IsActive || (lastScroll != 0 && Stopwatch.GetElapsedTime(lastScroll).TotalMilliseconds < 150)))
        {
            RefreshLater();
            return;
        }
        var anchorId = model.AnchorId;
        var anchorSpec = model.AnchorSpec;
        model.AnchorId = null;
        model.AnchorSpec = null;
        var loading = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        loading.Tick += (_, _) =>
        {
            loading.Stop();
            if (generation == version && !preserve)
            {
                var skeletons = new PagedItems();
                for (int i = 0; i < 6; i++) skeletons.Add(new Skeleton());
                list.ItemsSource = skeletons;
            }
        };
        loading.Start();
        try
        {
            await actions.Ready;
            if (generation != version) return;
            if (ReadGate is { } gate) await gate();
            if (model.State == null)
            {
                listStateWaits++;
                try { await pendingListState; }
                finally { listStateWaits--; }
                if (generation != version) return;
                var state = await actions.States.ReadAsync(model.Key, model.MakeSpec().State);
                if (generation != version) return;
                model.State = state;
            }
            if (model.Target is ArtistRef artist)
            {
                var types = await actions.Catalogue.TypesAsync(artist.ArtistId);
                if (generation != version) return;
                artistTypes = types;
                if (types.Count < 2) model.ArtistType = null;
                else if (!types.Any(t => t.Type == model.ArtistType))
                    model.ArtistType = types.Any(t => t.Type == "album") ? "album" : types[0].Type;
            }
            var spec = model.MakeSpec();
            var source = actions.Catalogue.List(spec);
            var total = await source.TotalsAsync();
            // The page of an album stays when its last track is hidden.
            var details = model.Target is AlbumRef album ? AlbumAsync(album.ReleaseId) : model.Target is { } target ? actions.ObjectAsync(target) : Task.FromResult<ListRow?>(null);
            if (total.Count is > 0 and <= LibraryListSource.PageSize && model.Target is AlbumRef or ArtistRef or PlaylistRef)
                await Task.WhenAll(details, source.GetPageAsync(0));
            var info = await details;
            if (generation != version) return;
            if (model.Target is ArtistRef && info == null) total = new(0, 0);
            owner = info;
            model.Smart = info is { Status: "smart" };
            if (model.Smart || spec.Section == Section.Playlists)
                smartWatch ??= actions.Smart.Watch(() => Dispatcher.UIThread.Post(() =>
                {
                    if (attached && (model.Smart || model.MakeSpec().Section == Section.Playlists)) RefreshCatalogue();
                }), includeLibrary: model.Smart);
            else
            {
                smartWatch?.Dispose();
                smartWatch = null;
            }
            await LoadReasonsAsync(info);
            if (generation != version) return;
            var items = new PagedItems();
            var emptyPlaylistsShown = false;
            if (model.Overview || model.RootSection == Section.Playlists)
                emptyPlaylistsShown = await AddOverview(items, model.Overview, total.Count == 0 && spec.Query.Length == 0 && spec.State.Active.Count == 0);
            else if (model.Target != null) await AddHeader(items, spec, total, info);
            else if (model.RootSection == Section.Artists)
            {
                await AddFollowedArtists(items);
                await AddTransferredArtists(items);
            }
            if (generation != version) return;
            var start = items.Count;
            var albumGrid = spec.Section == Section.Albums && spec.State.Grid && !model.Selecting;
            layoutColumns = Columns;
            items.Add(source, spec, total.Count, albumGrid ? Columns : 1);
            if (model.Target is AlbumRef withHidden && info is not null && !model.Selecting && spec.Query.Length == 0) await AddHiddenTracks(items, withHidden);
            // An album whose tracks are all hidden says so in its header.
            var allHidden = model.Target is AlbumRef && info is { Status: "hidden" } && spec.Query.Length == 0;
            if (total.Count == 0 && !allHidden && !emptyPlaylistsShown && !model.Overview && (model.RootSection != Section.Playlists || playlistFolders == 0) && (model.Target is not FolderRef || nestedFolders == 0)) items.Add(Empty(spec));
            if (model.Target is ArtistRef discographyArtist && info is not null && discographyPages is not null && !model.Selecting && !model.Searching)
            {
                hasArtistDiscography ??= await actions.Catalogue.IsNormalArtistAsync(discographyArtist.ArtistId);
                if (generation != version) return;
                if (hasArtistDiscography == true && discography is null)
                {
                    discography = discographyPages.Artist(new(info.Title, discographyArtist.ArtistId));
                    discography.PropertyChanged += (_, change) =>
                    {
                        if (!attached)
                            return;
                        if (change.PropertyName is nameof(discography.Selecting) or nameof(discography.Selected) or nameof(discography.Estimating))
                            BuildBottom(model.MakeSpec(), totals);
                        if (change.PropertyName == nameof(discography.Selecting))
                            RegisterMode();
                    };
                    discographySection = new Discography.DiscographySection(discography, discographyPages, this);
                    artistSongs = discographyPages.Songs(discography, this);
                }
                if (discographySection is not null)
                    items.Add(discographySection);
                if (artistSongs is not null)
                    items.Add(artistSongs);
            }
            await AddTail(items);
            await AddSimilarArtists(items);
            // Object headers already show the count.
            if (spec.Section != Section.Playlists && !model.Selecting && model.Target is not (AddTracksRef or AlbumRef or ArtistRef or PlaylistRef))
                items.Add(Ui.Text(total.Format(spec.Section), "Caption", 2));
            if (generation != version) return;
            if (model.Target is AddTracksRef add) existing = (await actions.Playlists.ItemsAsync(add.PlaylistId)).Select(x => x.Track).ToHashSet();
            var letters = spec.Section != Section.History && spec.State.Sort == ListSort.Name && total.Count > 50 ? await source.BucketsAsync() : new Dictionary<string, int>();
            if (firstImportLoad && model.Target is RecentlyAddedRef recent && recent.TrackIds.Count > 0 && anchorId == null)
            {
                firstImportLoad = false;
                anchorId = await actions.Catalogue.CommonReleaseAsync([recent.TrackIds[0]]);
            }
            if (generation != version) return;
            var unchanged = preserve && list.ItemsSource is PagedItems before ? await UnchangedAsync(before, items) : [];
            if (generation != version) return;
            // Do not change the collection under a moving finger or interrupt an inertial scroll.
            if (preserve && (listInteraction.IsActive || scrollRevision != initialRevision || initialOffset != listScroller?.Offset)) { RefreshLater(); return; }
            var anchor = preserve ? Anchor() : null;
            if (anchor is { } at) anchorId = model.RowId(at.Row);
            var position = anchorId is long id ? await items.IndexOfRowAsync(anchor?.Spec ?? anchorSpec ?? spec, id, model.EditablePlaylist) : -1;
            if (generation != version) return;
            if (preserve && (listInteraction.IsActive || scrollRevision != initialRevision || initialOffset != listScroller?.Offset)) { RefreshLater(); return; }
            if (info != null) title.Text = info.Title;
            bool lettersChanged = !letters.SequenceEqual(buckets);
            var overviewMoved = model.Overview && firstRow != start;
            firstRow = start;
            main = source; totals = total; buckets = letters;
            items.Shown();
            if (preserve && list.ItemsSource is PagedItems current)
            {
                // Only a changed arrangement of the shelves can move kept controls between slots.
                // Adding or removing playlists below them keeps the shelves attached.
                if (overviewMoved && current.Count != items.Count)
                {
                    list.ItemsSource = items;
                }
                else
                {
                    var realized = list.GetRealizedContainers().Select(list.IndexFromContainer).Order().ToList();
                    current.RefreshFrom(items, realized.FirstOrDefault(-1), realized.LastOrDefault(-1), unchanged);
                }
                if (letterButton != null)
                {
                    letterButton.IsVisible = letters.Count > 0;
                    tools.IsVisible = tools.Children.Any(child => child.IsVisible);
                }
            }
            else
            {
                // The blocks of an artist differ in height by hundreds of points, and a panel that guesses the height of what is not built
                // throws the page back and forth under the finger. There are few of them: all are built.
                if (model.Target is ArtistRef && items.Count <= MostWholeRows && wholePanel is null)
                    list.ItemsPanel = wholePanel = new FuncTemplate<Panel?>(() => new StackPanel());
                list.ItemsSource = items;
                if (!model.Searching && model.Target is not AddTracksRef && !model.Editing) BuildTop();
                else { BuildTools(); RegisterMode(); }
            }
            UpdateTitle(listScroller);
            WatchRows();
            BuildBottom(spec, total);
            if (!preserve || lettersChanged)
            {
                if (scrubber != null) viewport.Children.Remove(scrubber);
                scrubber = null;
                list.Margin = default;
                if (letters.Count > 0)
                {
                    scrubber = new AlphabetScrubber(list, letters, Jump, actions.Haptics);
                    viewport.Children.Add(scrubber);
                }
            }
            // The confirmation takes some height from the returning page. Reveal only what no longer fits.
            if (model.RevealAddedTracks && total.Count > 0 && !ShowPlaylistTools(total.Count, spec))
            {
                list.UpdateLayout();
                list.ScrollIntoView(start + total.Count - 1);
            }
            else if (position >= 0)
            {
                list.UpdateLayout();
                list.ScrollIntoView(position);
                list.UpdateLayout();
                if (list.ContainerFromIndex(position) is { } container && listScroller is { } scroll &&
                    container.TranslatePoint(default, scroll) is { } p)
                    scroll.Offset = new(scroll.Offset.X, scroll.Offset.Y + p.Y - (anchor?.Offset ?? 0));
            }
            else if (preserve && model.Overview && initialOffset != listScroller?.Offset && initialOffset is { } offset && listScroller is { } overviewScroll)
            {
                list.UpdateLayout();
                overviewScroll.Offset = offset;
            }
            model.RevealAddedTracks = false;
        }
        finally { loading.Stop(); }
    }

    private async Task<ListRow?> AlbumAsync(long release) =>
        (await actions.Catalogue.List(new(Section.Albums, new(ListSort.Name), Album: release) { Hidden = true }).GetPageAsync(0)).FirstOrDefault();

    private (ListRow Row, ListSpec Spec, double Offset)? Anchor()
    {
        if (listScroller is not { } scroll) return null;
        foreach (var item in list.GetRealizedContainers().OrderBy(list.IndexFromContainer))
        {
            var point = item.TranslatePoint(default, scroll);
            if (point == null || point.Value.Y + item.Bounds.Height <= 0) continue;
            if (item.DataContext is not ListSlot { Spec: { } spec }) continue;
            if (item.GetVisualDescendants().FirstOrDefault(c => c is Control { Tag: ListRow }) is Control { Tag: ListRow row })
                return (row, spec, point.Value.Y);
        }
        return null;
    }
}
