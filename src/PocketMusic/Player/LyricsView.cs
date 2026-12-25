using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Input;
using PocketMusic.Core.Presentation;
using Avalonia.Animation.Easings;
using PocketMusic.DesignSystem;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.DesignSystem.Motion;
using PocketMusic.Shell;
using PocketMusic.Texts;

namespace PocketMusic.Player;

/// <summary>
/// The full-screen lyrics of a track. Synced lyrics of the playing track highlight the current line and keep it at a third of the
/// height; every line is its own control, so TalkBack reads them one by one and a touch seeks to a timed line. A track without
/// lyrics shows why and what can be done about it.
/// </summary>
public sealed class LyricsView : Grid
{
    /// <summary>
    /// How long the scroll to the current line runs.
    /// </summary>
    public static readonly TimeSpan FollowDuration = TimeSpan.FromMilliseconds(300);

    /// <summary>
    /// The height of the fades at the edges of the lines.
    /// </summary>
    internal const double FadeHeight = 32;

    /// <summary>
    /// The room inside the highlight of a selected line, left and right of its text.
    /// </summary>
    internal const double LinePadding = 12;

    /// <summary>
    /// The height of the empty line between two verses.
    /// </summary>
    private const double BlankHeight = 16;

    private static readonly Color Page = Color.FromRgb(11, 12, 15);

    /// <summary>
    /// Gets the colour of the page, for a host that shows it in a tab.
    /// </summary>
    public static IBrush PageBrush { get; } = new SolidColorBrush(Page);

    /// <summary>
    /// How much of the colour of the cover tints the page: at most this much of white still leaves the muted lines above 4.5:1.
    /// </summary>
    private const double TintShare = .15;
    private static readonly IBrush Muted = new SolidColorBrush(Color.FromRgb(0xA9, 0xAF, 0xBA));
    private static readonly IBrush Selected = new SolidColorBrush(Color.FromArgb(64, 0x8A, 0xB4, 0xFF));

    private readonly LyricsViewModel _model;
    private readonly ScrollViewer _scroll = new() { Name = "LyricsScroll" };
    private readonly StackPanel _lines = new() { Name = "LyricsLines", Spacing = 8, Margin = new Thickness(24, 16) };
    private readonly ContentControl _state = new() { Name = "LyricsState", IsVisible = false, VerticalAlignment = VerticalAlignment.Center };
    private readonly Grid _header;
    private readonly Artwork _cover = new(56, 8) { Name = "LyricsCover" };
    internal Artwork Cover => _cover;
    private readonly TextBlock _title;
    private readonly TextBlock _artist;
    private readonly Button _menu;
    private readonly Button _return;
    private readonly Button _share;
    private readonly Border _selectionBar;
    private readonly TextBlock _selected;
    private readonly TextBlock _hint;
    private readonly List<Control> _edges = [];
    private readonly SolidColorBrush _backdrop = new(Page);
    private readonly List<(GradientStop Stop, bool Opaque)> _fadeStops = [];
    private Bitmap? _loadedCover;
    private string? _coverHash;
    private ThemeService.AccentScope? _accent;
    private int _coverVersion;
    private int _shownCurrent = -1;
    private int _styledCurrent = -1;
    private readonly bool _beside;
    private bool _held;
    private bool _openedAtLine;
    private bool _gliding;
    private int _followVersion;

    /// <summary>
    /// Creates the page.
    /// </summary>
    /// <param name="model">
    /// The lyrics.
    /// </param>
    /// <param name="close">
    /// Closes the page.
    /// </param>
    /// <param name="beside">
    /// Whether the lyrics are a part of the wide player, which shows the cover and the title itself.
    /// </param>
    public LyricsView(LyricsViewModel model, Action close, bool beside = false)
    {
        _beside = beside;
        _model = model;
        Name = "Lyrics";
        DataContext = model;
        RowDefinitions = new("Auto,*");

        // The page is dark wherever it is shown: its accent pair is the dark one, so a filled button keeps its light label off a
        // light accent («Найти текст», «Поделиться»), and the cover's own colour replaces it once read.
        Resources["Accent"] = new SolidColorBrush(Color.FromUInt32(0xFF000000 | Core.Presentation.Color.AccentResolver.Default(true).Packed));
        Resources["Accent.Label"] = new SolidColorBrush(Color.FromUInt32(0xFF000000 | Core.Presentation.Color.AccentResolver.Label(true).Packed));

        // The colour of the cover tints the whole page, evenly, so the fades at the edges of the lines match it everywhere.
        Background = _backdrop;

        var phone = HostFeatures.Current.IsPhone;
        var back = Ui.IconButton(phone ? Icons.KeyboardArrowDown : Icons.Close, phone ? ShellTexts.Collapse : ShellTexts.Close, close);
        back.Name = "LyricsClose";
        _title = Ui.Text(model.Title, "Headline", 2);
        _title.Name = "LyricsTitle";
        _title.Foreground = Brushes.White;
        AutomationProperties.SetHeadingLevel(_title, 1);
        _artist = Ui.Text(model.Artist, "Subhead");
        _artist.Name = "LyricsArtist";
        _artist.Foreground = Muted;
        _menu = Ui.IconButton(Icons.MoreVert, ShellTexts.LyricsMenu, ShowMenu);
        _menu.Name = "LyricsMenuButton";
        _header = new Grid { ColumnDefinitions = new("Auto,Auto,*,Auto,Auto"), ColumnSpacing = 12, Margin = new Thickness(4, 4, 4, 8) };
        _header.Place(back, phone ? 0 : 4);
        _header.Place(_cover, 1);
        _header.Place(new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { _title, _artist } }, 2);
        _header.Place(_menu, 3);
        this.Place(_header, 0);

        _scroll.Content = _lines;

        // The whole gesture is manual: following stops while the finger is down and the three seconds start when it lifts.
        _scroll.AddHandler(PointerPressedEvent, (_, _) => Manual(model.GestureStarted), RoutingStrategies.Tunnel, true);
        _scroll.AddHandler(PointerReleasedEvent, (_, _) => Manual(model.ScrolledByHand), RoutingStrategies.Tunnel, true);
        _scroll.AddHandler(PointerCaptureLostEvent, (_, _) => Manual(model.ScrolledByHand), RoutingStrategies.Tunnel | RoutingStrategies.Bubble, true);
        _scroll.AddHandler(PointerWheelChangedEvent, (_, _) => Manual(model.ScrolledByHand), RoutingStrategies.Tunnel);

        // A drag on a touch screen: once the scroll gesture takes the pointer, the release goes to the gesture and never reaches
        // the lines or the scroller, so the end of the gesture (with its inertia) is what starts the three seconds.
        _scroll.AddHandler(ScrollGestureEvent, (_, _) => Manual(model.GestureStarted), RoutingStrategies.Bubble, true);
        _scroll.AddHandler(ScrollGestureEndedEvent, (_, _) => Manual(model.ScrolledByHand), RoutingStrategies.Bubble, true);
        _scroll.SizeChanged += (_, _) => Pad();
        _scroll.VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Hidden;
        this.Place(_scroll, 0, 1);

        // The lines fade out under the header and at the bottom edge instead of running flush into them.
        var top = Fade("LyricsFadeTop", VerticalAlignment.Top);
        var bottom = Fade("LyricsFadeBottom", VerticalAlignment.Bottom);
        _edges.AddRange([top, bottom]);
        this.Place(top, 0, 1);
        this.Place(bottom, 0, 1);

        _state.Margin = new Thickness(24, 0);
        this.Place(_state, 0, 1);

        _return = Ui.Button(ShellTexts.ReturnToLine, model.Return, "secondary");
        _return.Name = "LyricsReturn";
        _return.HorizontalAlignment = HorizontalAlignment.Center;
        _return.VerticalAlignment = VerticalAlignment.Bottom;
        _return.Margin = new Thickness(0, 0, 0, 24);
        _return.IsVisible = false;
        AutomationProperties.SetName(_return, ShellTexts.ReturnToLine);
        this.Place(_return, 0, 1);

        // «Выбрано 3 · Поделиться»: the bar stands over the bottom edge while lines are being selected.
        _selected = Ui.Text(string.Empty, "Body");
        _selected.Name = "LyricsSelected";
        _selected.Foreground = Brushes.White;
        _hint = Ui.Text(string.Empty, "Caption", 2);
        _hint.Name = "LyricsHint";
        _hint.Foreground = Muted;
        _hint.IsVisible = false;
        _share = Ui.Button(ShellTexts.Share, () => _ = ShareAsync(), "primary");
        _share.Name = "LyricsShare";
        _share.IsVisible = false;
        AutomationProperties.SetName(_share, ShellTexts.Share);
        var cancel = Ui.IconButton(Icons.Close, ShellTexts.CancelSelection, model.ClearSelection);
        cancel.Name = "LyricsCancelSelection";
        var bar = new Grid { ColumnDefinitions = new("Auto,*,Auto"), ColumnSpacing = 12 };
        bar.Place(cancel, 0);
        bar.Place(new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { _selected, _hint } }, 1);
        bar.Place(_share, 2);
        _selectionBar = new Border
        {
            Name = "LyricsSelectionBar",
            Child = bar,
            IsVisible = false,
            VerticalAlignment = VerticalAlignment.Bottom,
            Padding = new Thickness(8, 8, 16, 8),
            CornerRadius = new CornerRadius(16),
            Margin = new Thickness(12, 0, 12, 12),
            Background = new SolidColorBrush(Color.FromRgb(0x23, 0x26, 0x2D)),
        };
        this.Place(_selectionBar, 0, 1);

        if (beside)
        {
            StandBeside();
        }

        BuildLines();
        ShowState();
        UpdateHeader();
        ViewLifetime.Observe(this, model, OnModelChanged);
        ViewLifetime.While(this, () => model.LinesChanged += OnLinesChanged, () => model.LinesChanged -= OnLinesChanged);
        SizeChanged += (_, _) => Follow(false);
        AttachedToVisualTree += (_, _) =>
        {
            _accent ??= (Application.Current as App)?.Theme.ForScreen(this);
            LoadCover();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            StopTween();
            ReleaseCover();
            _accent?.Dispose();
            _accent = null;
        };
    }

    /// <summary>
    /// Gets the controls of the lines.
    /// </summary>
    public IReadOnlyList<Control> Lines => _lines.Children;

    /// <summary>
    /// Gets the scroller.
    /// </summary>
    public ScrollViewer Scroller => _scroll;

    /// <summary>
    /// Gets or sets the sheets the menu «⋮» opens in; the nearest sheet host above the page otherwise.
    /// </summary>
    public SheetHost? Sheets { get; set; }

    /// <summary>
    /// Gets or sets the snackbars the menu «⋮» reports to; the app's own otherwise.
    /// </summary>
    public SnackbarQueue? Snackbars { get; set; }

    private async Task ShareAsync()
    {
        if (await _model.ShareOrCopyAsync() is { } told) (Snackbars ?? Ui.Service<SnackbarQueue>())?.Show(new(told));
    }

    /// <summary>
    /// Keeps the content inside the safe area.
    /// </summary>
    /// <param name="insets">
    /// The safe area.
    /// </param>
    public void SetInsets(Thickness insets)
    {
        Margin = default;
        _header.Margin = new Thickness(insets.Left + 4, insets.Top + 4, insets.Right + 4, 8);
        _scroll.Margin = new Thickness(insets.Left, 0, insets.Right, insets.Bottom);
        _state.Margin = new Thickness(insets.Left + 24, 0, insets.Right + 24, insets.Bottom);
        _selectionBar.Margin = new Thickness(insets.Left + 12, 0, insets.Right + 12, insets.Bottom + 12);
        foreach (var fade in _edges)
        {
            fade.Margin = fade.VerticalAlignment == VerticalAlignment.Bottom ? new Thickness(0, 0, 0, insets.Bottom) : default;
        }
    }

    private Border Fade(string name, VerticalAlignment edge)
    {
        var top = edge == VerticalAlignment.Top;
        var clear = Color.FromArgb(0, Page.R, Page.G, Page.B);
        var from = new GradientStop(top ? Page : clear, 0);
        var to = new GradientStop(top ? clear : Page, 1);
        _fadeStops.Add((from, top));
        _fadeStops.Add((to, !top));
        return new Border
        {
            Name = name,
            Height = FadeHeight,
            VerticalAlignment = edge,
            IsHitTestVisible = false,
            Background = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
                GradientStops =
                [
                    from,
                    to,
                ],
            },
        };
    }

    // The player around the lyrics tells the track and closes them: only the lines are left, on its own background.
    private void StandBeside()
    {
        Background = null;
        _header.Children.Remove(_menu);
        Children.Remove(_header);
        foreach (var fade in _edges)
        {
            Children.Remove(fade);
        }

        _edges.Clear();
        _scroll.OpacityMask = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
            GradientStops = [new(Colors.Transparent, 0), new(Colors.White, .1), new(Colors.White, .9), new(Colors.Transparent, 1)],
        };
        _menu.HorizontalAlignment = HorizontalAlignment.Right;
        _menu.VerticalAlignment = VerticalAlignment.Top;
        this.Place(_menu, 0, 1);
    }

    /// <summary>
    /// One control per line, for synced and for plain lyrics alike: TalkBack reads each line whole, a touch seeks to a timed line,
    /// a long press starts the selection.
    /// </summary>
    private void BuildLines()
    {
        _lines.Children.Clear();
        _shownCurrent = -1;
        for (var i = 0; i < _model.Lines.Count; i++)
        {
            var index = i;
            var text = _model.Lines[i].Text;
            if (_model.IsBlank(i))
            {
                // The empty line between two verses is room, not something to stop at, touch or select: no element for TalkBack.
                _lines.Children.Add(new Border { Name = "LyricsLine" + i, Height = BlankHeight, IsHitTestVisible = false, Focusable = false });
                continue;
            }

            var label = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Foreground = Brushes.White };
            label.Classes.Add(_beside ? "TextTitle2" : "TextBody");

            // The highlight of a selected line reaches past the text on both sides; the text itself stays in line with the header.
            var line = new ItemSurface(text)
            {
                Name = "LyricsLine" + i,
                Content = label,
                Padding = new Thickness(LinePadding, 4),
                Margin = new Thickness(-LinePadding, 0),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
            };
            line.Click += (_, _) =>
            {
                if (_held)
                {
                    _held = false;
                    return;
                }

                _model.Tap(index);
            };
            line.SetValue(InputElement.IsHoldingEnabledProperty, true);
            line.SetValue(InputElement.IsHoldWithMouseEnabledProperty, true);
            line.Holding += (_, e) =>
            {
                if (e.HoldingState != HoldingState.Started)
                {
                    return;
                }

                _held = true;
                if (_model.IsSelecting)
                {
                    _model.Extend(index);
                }
                else
                {
                    _model.StartSelection(index);
                }
            };
            _lines.Children.Add(line);
        }

        UpdateLines();
        UpdateSelection();
        Pad();
    }

    /// <summary>
    /// A manual scroll: a follow still waiting to run is dropped and a running one stops where it is.
    /// </summary>
    /// <param name="report">
    /// Tells the model.
    /// </param>
    private void Manual(Action report)
    {
        _followVersion++;
        StopTween();
        report();
    }

    /// <summary>
    /// Scrolls to a line. The scroller takes its new offset at once; when animated, the lines start where they stood and glide to
    /// their place over <see cref="FollowDuration"/> as a composition animation, so the motion runs on the render thread and the
    /// UI thread does nothing in time with the music.
    /// </summary>
    /// <param name="target">
    /// The offset.
    /// </param>
    /// <param name="animate">
    /// Whether the lines glide to their place.
    /// </param>
    private void ScrollTo(double target, bool animate)
    {
        var from = _scroll.Offset.Y;
        _scroll.Offset = new Vector(0, target);
        var delta = target - from;
        if (!animate || Math.Abs(delta) < .5)
        {
            StopTween();
            return;
        }

        _gliding = true;
        Motion.AnimateVector(_lines, "Translation", FollowDuration, new Vector3D(0, delta, 0), default, new CubicEaseOut());
    }

    /// <summary>
    /// Ends a glide that is still running: the lines stand where the scroller has them (a finger on the lyrics, a pause).
    /// </summary>
    private void StopTween()
    {
        if (!_gliding)
        {
            return;
        }

        _gliding = false;
        Motion.AnimateVector(_lines, "Translation", TimeSpan.FromMilliseconds(1), default, default);
    }

    /// <summary>
    /// Room above the first line and below the last, so that each can stand at a third of the height.
    /// </summary>
    private void Pad()
    {
        var height = _scroll.Bounds.Height;
        if (height <= 0)
        {
            return;
        }

        var follows = _model.IsSynced && _model.IsCurrentTrack;
        _lines.Margin = follows ? new Thickness(24, height / 3, 24, height * 2 / 3) : new Thickness(24, 16, 24, 16 + FadeHeight + 72);
        if (follows)
        {
            Follow(false);
        }
        else
        {
            OpenAtLine();
        }
    }

    private void OnLinesChanged()
    {
        BuildLines();
        ShowState();
    }

    private void OnModelChanged(string? property)
    {
        if (property is null or nameof(LyricsViewModel.State) or nameof(LyricsViewModel.ShowSkeleton) or nameof(LyricsViewModel.CanFind))
        {
            ShowState();
        }

        if (property is null or nameof(LyricsViewModel.ShowReturn))
        {
            _return.IsVisible = _model.ShowReturn && !_model.IsSelecting;
            if (!_model.ShowReturn)
            {
                Follow(true);
            }
        }

        if (property is nameof(LyricsViewModel.CurrentIndex))
        {
            // Only the line that was current and the line that is: the rest of the lines are not touched in time with the music.
            var previous = _styledCurrent;
            StyleLine(previous);
            StyleLine(_model.CurrentIndex);
            if (Ui.Animations && _model.CurrentIndex >= 0 && _model.CurrentIndex != previous
                && _lines.Children[_model.CurrentIndex] is Button { Content: TextBlock label })
            {
                Motion.Animate(label, "Opacity", FollowDuration, .6f, 1);
            }

            Follow(true);
        }

        if (property is null or nameof(LyricsViewModel.IsCurrentTrack))
        {
            // The track of the page began to play (a touch on a line started it): the page follows from now on.
            Pad();
            UpdateLines();
        }

        if (property is nameof(LyricsViewModel.IsPlaying) && !_model.IsPlaying)
        {
            // Pause: the current line stays highlighted and the motion stops.
            StopTween();
        }

        if (property is null or nameof(LyricsViewModel.SelectedCount) or nameof(LyricsViewModel.IsSelecting) or nameof(LyricsViewModel.Hint))
        {
            UpdateSelection();
        }

        if (property is nameof(LyricsViewModel.IsSelecting) && !_model.IsSelecting)
        {
            // The selection is over: the page goes back to the line that sounds.
            Follow(true);
        }

        if (property is null or nameof(LyricsViewModel.Title))
        {
            UpdateHeader();
            if (property is not null)
            {
                LoadCover();
            }
        }
    }

    private void UpdateHeader()
    {
        _title.Text = _model.Title;
        _artist.Text = _model.Artist;
        _artist.IsVisible = _model.Artist.Length > 0;
        AutomationProperties.SetName(_title, ShellTexts.LyricsOf(_model.Title));
    }

    /// <summary>
    /// The lines, or the state that stands in their place: «Текста нет» with «Найти текст», skeletons while the search runs,
    /// and the outcomes of the search.
    /// </summary>
    private void ShowState()
    {
        var text = _model.State == LyricsScreenState.Text;
        _scroll.IsVisible = text;
        _menu.IsVisible = _model.CanSelect;
        foreach (var fade in _edges)
        {
            fade.IsVisible = text;
        }

        _state.IsVisible = !text && _model.State != LyricsScreenState.Loading;
        if (text || _model.State == LyricsScreenState.Loading)
        {
            // While the lyrics of a new track are read the page is empty: no line of the previous track stays.
            _state.Content = null;
            return;
        }

        _state.Content = _model.State switch
        {
            LyricsScreenState.Searching when _model.ShowSkeleton => Skeletons(),
            LyricsScreenState.Searching or LyricsScreenState.Empty =>
                State("LyricsEmpty", ShellTexts.LyricsNone, string.Empty, ShellTexts.FindLyrics, () => _ = _model.FindAsync(), _model.State == LyricsScreenState.Empty),
            LyricsScreenState.Instrumental => State("LyricsInstrumental", ShellTexts.LyricsInstrumental, string.Empty),
            LyricsScreenState.NotFound => State("LyricsNotFound", ShellTexts.LyricsNotFound, string.Empty),
            LyricsScreenState.Offline =>
                State("LyricsOffline", ShellTexts.LyricsOfflineTitle, ShellTexts.LyricsOfflineText, ShellTexts.LyricsRetry, () => _ = _model.FindAsync()),
            LyricsScreenState.Unavailable =>
                State("LyricsUnavailable", ShellTexts.LyricsUnavailableTitle, ShellTexts.LyricsUnavailableText, ShellTexts.LyricsRetry, () => _ = _model.FindAsync()),
            _ => State("LyricsDisabled", ShellTexts.LyricsDisabled, string.Empty, ShellTexts.LyricsEnable, _model.EnableSearch),
        };
    }

    private ScrollViewer State(string name, string title, string text, string? action = null, Action? run = null, bool enabled = true)
    {
        var state = new EmptyState(Icons.Lyrics, title, text, action, run is null ? null : new RelayCommand(run, () => enabled && _model.CanFind || name == "LyricsDisabled"))
        {
            Name = name,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        foreach (var child in state.Children)
        {
            child.HorizontalAlignment = HorizontalAlignment.Center;
            switch (child)
            {
                case TextBlock label:
                    label.TextAlignment = TextAlignment.Center;
                    label.Foreground = label.Classes.Contains("TextHeadline") ? Brushes.White : Muted;
                    label.IsVisible = !string.IsNullOrEmpty(label.Text);
                    break;
                case Button button:
                    button.Name = name + "Action";
                    button.MinHeight = 48;
                    if (button.Content is string caption)
                    {
                        AutomationProperties.SetName(button, caption);
                    }

                    break;
            }
        }

        return state.InPage();
    }

    /// <summary>
    /// Skeletons of lines in place of the text while «Найти текст» waits longer than 150 ms.
    /// </summary>
    private static Control Skeletons()
    {
        var lines = new StackPanel { Name = "LyricsSkeleton", Spacing = 16 };
        foreach (var width in new[] { .9, .7, .8, .5, .85, .6 })
        {
            lines.Children.Add(new Skeleton { Height = 20, CornerRadius = new CornerRadius(6), HorizontalAlignment = HorizontalAlignment.Left, Width = 320 * width });
        }

        AutomationProperties.SetName(lines, ShellTexts.LyricsSearching);
        return lines;
    }

    /// <summary>
    /// The current line of the playing track in <c>title2</c> at full brightness, the others muted but readable; the lyrics of a
    /// track that does not play, and plain lyrics, in one brightness.
    /// </summary>
    private void UpdateLines()
    {
        for (var i = 0; i < _lines.Children.Count; i++)
        {
            StyleLine(i);
        }
    }

    private void StyleLine(int index)
    {
        if (index < 0 || index >= _lines.Children.Count || _lines.Children[index] is not Button { Content: TextBlock label } line)
        {
            return;
        }

        var follows = _model.IsSynced && _model.IsCurrentTrack;
        var current = follows && index == _model.CurrentIndex;
        if (current)
        {
            _styledCurrent = index;
        }
        else if (_styledCurrent == index)
        {
            _styledCurrent = -1;
        }

        label.Classes.Set("TextTitle2", current || _beside);
        label.Classes.Set("TextBody", !current && !_beside);
        label.Foreground = current || !follows ? Brushes.White : Muted;

        // What a touch does, as TalkBack names it: «Перемотать к строке» for a timed line of the playing track, «Играть с этой
        // строки» for one of a track that does not play. A line without a time mark, and any line while lines are being selected,
        // has no such action.
        ActionMarker.Set(line, _model.IsSynced && _model.Lines[index].Time is not null && !_model.IsSelecting
            ? (_model.IsCurrentTrack ? ShellTexts.SeekToLine : ShellTexts.PlayFromLine)
            : null);
    }

    private void UpdateSelection()
    {
        var selecting = _model.IsSelecting;
        _selectionBar.IsVisible = selecting;
        _share.IsVisible = selecting && _model.SelectedCount > 0;
        // Before the first line is chosen the bar says what to do, not «Выбрано 0».
        _selected.Text = _model.SelectedCount == 0 ? ShellTexts.SelectLinesPrompt : ShellTexts.SelectedLines(_model.SelectedCount);
        _hint.Text = _model.Hint ?? string.Empty;
        _hint.IsVisible = !string.IsNullOrEmpty(_model.Hint);
        _return.IsVisible = _model.ShowReturn && !selecting;
        for (var i = 0; i < _lines.Children.Count; i++)
        {
            if (_lines.Children[i] is Button line)
            {
                line.Background = _model.IsSelected(i) ? Selected : Brushes.Transparent;
            }
        }

        UpdateLines();
    }

    /// <summary>
    /// The menu «⋮» of the page: «Выбрать строки» without a gesture.
    /// </summary>
    private void ShowMenu()
    {
        if ((Sheets ?? this.FindAncestorOfType<SheetHost>()) is not { } sheets || (Snackbars ?? Ui.Service<SnackbarQueue>()) is not { } snackbars)
        {
            // No sheet to show the menu in: its one action runs at once.
            _model.BeginSelection();
            return;
        }

        var actions = new[]
        {
            new[]
            {
                new MenuAction(ShellTexts.SelectLines, Icons.Lyrics, () =>
                {
                    _model.BeginSelection();
                    return null;
                }, _model.CanSelect),
            },
        };
        var sheet = ActionMenu.Create(_model.Title, _model.Artist, _cover.Source, actions, sheets, snackbars);
        sheets.Show(sheet, _menu);
    }

    /// <summary>
    /// The cover of the track, 56 dp, next to its title.
    /// </summary>
    private async void LoadCover()
    {
        _cover.Fallback = _model.Placeholder;
        if (_coverHash is not null && _coverHash == _model.ArtworkHash)
        {
            // Only the title changed: the cover is shown, or on its way.
            return;
        }

        var version = ++_coverVersion;
        _coverHash = _model.ArtworkHash;
        if (_model.ArtworkHash is null && _model.Placeholder is { } placeholder)
        {
            // An album without a cover colours the page from its placeholder picture, as «Сейчас играет» does.
            ShowCover(null);
            var colors = ArtworkPlaceholders.Palette(placeholder);
            _accent?.Set(colors);
            Tint(TintOf(colors.Vibrant!.Color));
            return;
        }

        if (_model.ArtworkHash is not { } hash || Ui.Service<ITrackInfoSource>() is not { } source)
        {
            return;
        }

        try
        {
            var bitmap = await source.LoadCoverAsync(hash, 160);
            if (version != _coverVersion)
            {
                bitmap?.Dispose();
                return;
            }

            ShowCover(bitmap);
            if (bitmap is null)
            {
                // It can be there the next time.
                _coverHash = null;
            }

            await LoadPaletteAsync(hash, version);
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException)
        {
            // The placeholder stays.
            if (version == _coverVersion)
            {
                _coverHash = null;
            }
        }
    }

    private void ShowCover(Bitmap? bitmap)
    {
        var previous = _loadedCover;
        _loadedCover = bitmap;
        _cover.Source = bitmap;
        previous?.Dispose();
    }

    /// <summary>
    /// The colours of the cover: the accent of the page (contrast-checked for the dark page) and the tint at its top.
    /// </summary>
    private async Task LoadPaletteAsync(string hash, int version)
    {
        if (Ui.Service<PocketMusic.Core.Platform.IArtworkPalette>() is not { } palette
            || Ui.Service<PocketMusic.Core.Library.Artwork.ThumbnailCache>() is not { } thumbnails
            || await thumbnails.GetThumbnailAsync(hash, 160) is not { } path)
        {
            return;
        }

        var colors = await palette.ReadAsync(hash, () => File.OpenRead(path), default);
        if (version != _coverVersion)
        {
            return;
        }

        _accent?.Set(colors);
        Tint((colors.Vibrant ?? colors.Dominant ?? colors.Muted) is { } swatch ? TintOf(swatch.Color) : Page);
    }

    private void Tint(Color color)
    {
        _backdrop.Color = color;
        foreach (var (stop, opaque) in _fadeStops)
        {
            stop.Color = opaque ? color : Color.FromArgb(0, color.R, color.G, color.B);
        }
    }

    /// <summary>
    /// The colour of the page: the page with a share of the colour of the cover.
    /// </summary>
    /// <param name="cover">
    /// The colour of the cover.
    /// </param>
    /// <returns>
    /// The tint.
    /// </returns>
    internal static Color TintOf(Core.Presentation.Color.Rgb cover)
    {
        var page = Core.Presentation.Color.Rgb.FromBytes(Page.R, Page.G, Page.B);
        return Color.FromUInt32(0xFF000000 | page.Mix(cover, TintShare).Packed);
    }

    private void ReleaseCover()
    {
        _coverVersion++;
        _coverHash = null;
        Tint(Page);
        ShowCover(null);
    }

    /// <summary>
    /// Scrolls so the current line stands at a third of the height.
    /// </summary>
    /// <param name="animate">
    /// Whether the scroll runs 300 ms.
    /// </param>
    private void Follow(bool animate)
    {
        // While lines are being selected they stay where the owner sees them: a line moving under the finger gets the wrong touch.
        if (!_model.IsSynced || !_model.IsCurrentTrack || !_model.Follow.IsFollowing || _model.IsSelecting || _model.CurrentIndex < 0
            || _model.CurrentIndex >= _lines.Children.Count)
        {
            return;
        }

        var version = ++_followVersion;
        Dispatcher.UIThread.Post(() =>
        {
            // A manual scroll that started after this follow was queued wins.
            if (version != _followVersion || !_model.Follow.IsFollowing || _model.IsSelecting || _model.CurrentIndex < 0 || _model.CurrentIndex >= _lines.Children.Count)
            {
                return;
            }

            ScrollTo(OffsetOf(_model.CurrentIndex), animate && Ui.Animations && _shownCurrent >= 0);
            _shownCurrent = _model.CurrentIndex;
        }, DispatcherPriority.Loaded);
    }

    /// <summary>
    /// The page opened for a line a search found: the line stands at a third of the height once, then the owner scrolls.
    /// </summary>
    private void OpenAtLine()
    {
        if (_openedAtLine || _model.ScrollToLine is not { } index || index < 0 || index >= _lines.Children.Count)
        {
            return;
        }

        _openedAtLine = true;
        Dispatcher.UIThread.Post(() => ScrollTo(OffsetOf(index), false), DispatcherPriority.Loaded);
    }

    /// <summary>
    /// The scroll offset that puts the middle of a line at a third of the height. A line taller than what fits above that point
    /// (large type) stands lower, below the fade under the header, so that its first words are neither cut off nor dimmed.
    /// </summary>
    private double OffsetOf(int index)
    {
        var line = _lines.Children[index];
        var top = (line.TranslatePoint(default, _lines)?.Y ?? 0) + _lines.Margin.Top;

        // The top of the line never goes under the fade below the header.
        var target = Math.Min(top + line.Bounds.Height / 2 - _scroll.Viewport.Height / 3, top - FadeHeight);
        return Math.Clamp(target, 0, Math.Max(0, _scroll.Extent.Height - _scroll.Viewport.Height));
    }
}
