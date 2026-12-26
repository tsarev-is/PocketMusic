using Avalonia;
using Avalonia.Animation;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using PocketMusic.Core.Presentation;
using PocketMusic.Core.Presentation.Color;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Resources;
using PocketMusic.Search;
using PocketMusic.Shell;
using PocketMusic.Texts;

namespace PocketMusic.Player;

/// <summary>
/// The mini player over the tab bar: the 2 dp progress line on top, cover 44 dp, title and artist on a line each, «играть/пауза»
/// and «следующий», on the surface tinted with the accent.
/// </summary>
public sealed class MiniPlayerView : Border
{
    /// <summary>
    /// Height at the normal font size.
    /// </summary>
    public const double BaseHeight = 64;

    /// <summary>
    /// Height at the largest font size.
    /// </summary>
    public const double MaxHeightAtLargeFont = 80;

    private readonly MiniPlayerViewModel _model;
    private readonly Artwork _cover = new(ArtworkSize.MiniPlayer);
    private readonly TextBlock _title = new() { Name = "MiniTitle", MaxLines = 1, TextTrimming = TextTrimming.CharacterEllipsis, FontWeight = FontWeight.Medium };
    private readonly TextBlock _artist = new() { Name = "MiniArtist", MaxLines = 1, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly StackPanel _line = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _badge = new() { Name = "MiniPreview", IsVisible = false, FontWeight = FontWeight.Medium };
    private readonly ItemSurface _open;
    private readonly Button _close;
    private Button? _next;
    private readonly PlayPauseButton _playPause = new() { Name = "MiniPlayPause" };
    private readonly Border _progress = new() { Name = "MiniProgress", Height = 2, HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly ScaleTransform _progressScale = new(0, 1);
    private readonly TextBlock _increment = new() { Name = "MiniIncrement", IsVisible = false, VerticalAlignment = VerticalAlignment.Center };
    private TrackSwipe? _entering;
    private int _incrementVersion;
    private long _progressSecond;
    private bool? _previewShown;

    /// <summary>
    /// Creates the mini player.
    /// </summary>
    /// <param name="model">
    /// Its view model.
    /// </param>
    public MiniPlayerView(MiniPlayerViewModel model)
    {
        _model = model;
        Name = "MiniPlayer";
        DataContext = model;
        MinHeight = BaseHeight;
        MaxHeight = MaxHeightAtLargeFont;
        Transitions = [new BrushTransition { Property = BackgroundProperty, Duration = DesignSystem.Motion.Motion.Long }];

        // Title and artist on a line each.
        _title.Classes.Add("TextBody");
        _artist.Classes.Add("TextSubhead");
        _artist.Role(TextBlock.ForegroundProperty, "Text.Secondary");
        _badge.Text = OnlineSearchTexts.PreviewBadge;
        _badge.Classes.Add("TextCaption");
        _badge.Role(TextBlock.ForegroundProperty, "Accent");
        _line.Children.AddRange([_badge, _title, _artist]);
        _increment.Classes.Add("TextSubhead");
        _increment.Role(TextBlock.ForegroundProperty, "Accent");

        _open = new ItemSurface
        {
            Name = "MiniOpen",
            Haptics = model.Haptics,

            Padding = CoverMargin,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        var text = new Grid { Children = { _line, _increment } };
        var content = new Grid { ColumnDefinitions = new("Auto,*"), ColumnSpacing = 12 };
        content.Place(_cover, 0);
        content.Place(text, 1);
        _open.Content = content;
        Swipe = new SwipeGesture(_open, text, miniPlayer: true);
        ExpandSwipe = new SheetSwipe(this, true, e =>
        {
            var point = e.GetPosition(TopLevel.GetTopLevel(this));
            return !model.IsPreview && Swipe.Exclusion?.Contains(point.X, point.Y) != true;
        });
        ExpandSwipe.Started += () =>
        {
            Swipe.Cancel();
            _open.StopHold();
        };

        Swipe.Allows = swipe => swipe == TrackSwipe.Next ? _model.Session.CanSkipNext : _model.Session.CanSkipPrevious;

        // One gesture wins a pointer sequence: a swipe that took the pointer ends the long press, a long press that fired ends
        // the swipe.
        Swipe.Engaged += _open.StopHold;
        Swipe.Swiped += swipe =>
        {
            _entering = swipe;
            _model.Swiped(swipe == TrackSwipe.Next);

            // Without a new track (the end of the queue) the title comes back anyway.
            DispatcherTimer.RunOnce(() => Enter(), DesignSystem.Motion.Motion.Long);
        };
        _open.Click += (_, _) =>
        {
            if (Swipe.ConsumeClick())
                return;
            if (!IsTinted && Toggle is { } toggle) toggle();
            else model.Open();
        };

        // The surface answers for everything on it and lets no part of its content hear the mouse: the artist is found by the place.
        _open.AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (ArtistRequested is not { } open || !IsOnArtist(e) || !e.GetCurrentPoint(_open).Properties.IsLeftButtonPressed) return;
            e.Handled = true;
            open();
        }, RoutingStrategies.Tunnel);
        _open.PointerMoved += (_, e) => PointAtArtist(IsOnArtist(e));
        _open.PointerExited += (_, _) => PointAtArtist(false);

        _playPause.Click += (_, _) =>
        {
            _model.PlayPause();
            _playPause.Playing = _model.Session.ShowsPause;
        };
        var next = Ui.IconButton(Icons.SkipNext, ShellTexts.Next, _model.Next);
        next.Name = "MiniNext";
        _next = next;
        _close = Ui.IconButton(Icons.Close, OnlineSearchTexts.ClosePreview, _model.ClosePreview);
        _close.Name = "MiniClosePreview";
        _close.IsVisible = false;

        var row = new Grid { ColumnDefinitions = new("*,Auto,Auto,Auto"), Margin = new Thickness(0, 0, 4, 0) };
        row.Place(_open, 0);
        row.Place(_playPause, 1);
        row.Place(next, 2);
        row.Place(_close, 3);
        _progress.Role(BackgroundProperty, "Accent");

        // The line grows by a transform: a tick redraws it without a layout pass and without telling the screen reader.
        _progress.RenderTransformOrigin = new RelativePoint(0, .5, RelativeUnit.Relative);
        _progress.RenderTransform = _progressScale;
        AutomationProperties.SetAccessibilityView(_progress, AccessibilityView.Raw);
        var layout = new Grid { RowDefinitions = new("Auto,*") };
        layout.Place(_progress, 0);
        layout.Place(row, 0, 1);
        Child = layout;

        ViewLifetime.Observe(this, model, OnModelChanged);
        ViewLifetime.Observe(this, model.Session, OnSessionChanged);
        ViewLifetime.While(this, () => model.Appeared += OnAppeared, () => model.Appeared -= OnAppeared);
        ActualThemeVariantChanged += (_, _) => UpdateTint();
        SizeChanged += (_, _) => UpdateProgress();
        AttachedToVisualTree += (_, _) => UpdateTint();
    }

    /// <summary>
    /// Gets the surface that opens «Сейчас играет».
    /// </summary>
    public Button OpenButton => _open;

    /// <summary>
    /// Gets the swipe over the title.
    /// </summary>
    internal SwipeGesture Swipe { get; }
    internal SheetSwipe ExpandSwipe { get; }
    internal Artwork Cover => _cover;

    /// <summary>
    /// Gets or sets what a press does in the bar of a wide window, which stays under the full player.
    /// </summary>
    internal Action? Toggle { get; set; }

    /// <summary>
    /// Gets or sets whether the view colors its own background after the cover and draws the line of the position.
    /// </summary>
    internal bool IsTinted
    {
        get => _tinted;
        set
        {
            if (_tinted == value) return;
            _tinted = value;
            _progress.IsVisible = value;
            // In a wide window this is the left end of the bar: what plays, with a larger cover. The controls stand in the middle of it.
            MaxHeight = value ? MaxHeightAtLargeFont : double.PositiveInfinity;
            _cover.Width = _cover.Height = value ? CoverSize : WideCoverSize;
            // There the press fill is a card around the cover and the name, off the edges of the window.
            _open.Classes.Set("card", !value);
            _open.Margin = value ? default : new Thickness(8, 8, 0, 8);
            _open.Padding = value ? CoverMargin : new Thickness(8, 0, 12, 0);
            PointAtArtist(false);
            ShowButtons();
            UpdateTint();
        }
    }

    private bool _tinted = true;

    // Only the letters of the name, not the rest of its line.
    private bool IsOnArtist(PointerEventArgs e) => !IsTinted && ArtistRequested is not null && _artist.IsEffectivelyVisible
        && e.GetPosition(_artist) is var at && at.X >= 0 && at.Y >= 0 && at.Y < _artist.Bounds.Height && at.X < Math.Min(_artist.Bounds.Width, _artist.TextLayout.Width);

    private void PointAtArtist(bool on)
    {
        _artist.TextDecorations = on ? TextDecorations.Underline : null;
        _open.Cursor = on ? new Cursor(StandardCursorType.Hand) : null;
    }

    /// <summary>
    /// Mixes <c>surface1</c> with 12 % of the accent; the change runs 400 ms.
    /// </summary>
    /// <param name="accent">
    /// The accent, or <see langword="null"/> for the one on the screen.
    /// </param>
    public void UpdateTint(Rgb? accent = null)
    {
        if (!IsTinted)
        {
            // In a wide window the bar goes on past this view, in one plain color, and has a bar of its own for the position.
            Background = Brushes.Transparent;
            return;
        }

        if (this.TryFindResource("Surface1", ActualThemeVariant, out var surface) && surface is ISolidColorBrush s
            && this.TryFindResource("Accent", ActualThemeVariant, out var shown) && shown is ISolidColorBrush a)
        {
            var mixed = MiniPlayerTint.Of(ToRgb(s.Color), accent ?? ToRgb(a.Color));
            Background = new SolidColorBrush(Color.FromRgb(Byte(mixed.R), Byte(mixed.G), Byte(mixed.B)));
        }
    }

    /// <summary>
    /// The new track after a swipe: its title arrives from the side and its cover fades in.
    /// </summary>
    private void Enter()
    {
        if (_entering is not { } swipe)
        {
            return;
        }

        _entering = null;
        Swipe.EnterFrom(swipe);
        if (Ui.Animations)
        {
            DesignSystem.Motion.Motion.Animate(_cover, "Opacity", DesignSystem.Motion.Motion.Medium, 0, 1);
        }
    }

    private static Rgb ToRgb(Color color) => Rgb.FromBytes(color.R, color.G, color.B);

    private static byte Byte(double value) => (byte)Math.Round(Math.Clamp(value, 0, 1) * 255);

    private void OnAppeared()
    {
        UpdateLayout();
        if (Ui.Animations)
        {
            DesignSystem.Motion.Motion.SlideY(this, DesignSystem.Motion.Motion.Medium, Bounds.Height, 0);
        }
    }

    private void OnModelChanged(string? property)
    {
        if (property is null or nameof(MiniPlayerViewModel.IsVisible))
        {
            IsVisible = _model.IsVisible;
        }

        if (property is null or nameof(MiniPlayerViewModel.IncrementText))
        {
            // «+N в очереди» shows up and melts away; without animations it simply comes and goes.
            var text = _model.IncrementText;
            var version = ++_incrementVersion;
            if (text is not null)
            {
                _increment.Text = text;
                _increment.IsVisible = true;
                _line.IsVisible = false;
                if (Ui.Animations)
                {
                    DesignSystem.Motion.Motion.Animate(_increment, "Opacity", DesignSystem.Motion.Motion.Short, 0, 1);
                }
            }
            else if (_increment.IsVisible && Ui.Animations)
            {
                IncrementFading = true;
                DesignSystem.Motion.Motion.Animate(_increment, "Opacity", DesignSystem.Motion.Motion.Short, 1, 0);
                DispatcherTimer.RunOnce(() =>
                {
                    if (version == _incrementVersion)
                    {
                        HideIncrement();
                    }
                }, DesignSystem.Motion.Motion.Short);
            }
            else
            {
                HideIncrement();
            }
        }
    }

    private void HideIncrement()
    {
        IncrementFading = false;
        _increment.IsVisible = false;
        _line.IsVisible = true;
    }

    /// <summary>
    /// Gets whether «+N в очереди» is melting away, for tests.
    /// </summary>
    internal bool IncrementFading { get; private set; }

    private void OnSessionChanged(string? property)
    {
        var session = _model.Session;
        if (property is nameof(PlaybackSession.Current) && _entering is not null)
        {
            Enter();
        }

        if (property is null or nameof(PlaybackSession.Current) or nameof(PlaybackSession.State))
        {
            _title.Text = session.Title;
            _artist.Text = session.IsLoading ? session.ArtistLine : _model.RadioLabel ?? session.Artist;
            if (session.State.Remote is { } remote)
            {
                _artist.Text = !remote.IsReachable ? Loc.Format(Strings.Player_OutputLostDevice, remote.Device) : string.IsNullOrEmpty(_artist.Text) ? remote.Device : $"{remote.Device} · {_artist.Text}";
            }

            _artist.IsVisible = !string.IsNullOrEmpty(_artist.Text);
            ShowPreview(session.IsPreview);
            if (_next is { } next)
            {
                next.IsEnabled = session.CanSkipNext;
            }

            ShowButtons();

            if (_playPause.Playing != session.ShowsPause)
            {
                _playPause.Playing = session.ShowsPause;
            }

            AutomationProperties.SetName(OpenButton, _model.AccessibleName);
        }

        if (property is null or nameof(PlaybackSession.Cover))
        {
            // An album without a cover: the 44 dp slot takes the small shared picture, not the full one of «Сейчас играет».
            _cover.Fallback = session.CoverPlaceholder;
            _cover.Source = session.CoverPlaceholder is null ? session.Cover : null;
        }

        // Lyrics and the full seek bar follow quarter-second samples. The mini player is often
        // the only moving part on a settled page, so paint once per second and snap on pause.
        if (property is null or nameof(PlaybackSession.Current) ||
            property == nameof(PlaybackSession.PositionMs) && (!session.IsPlaying || session.PositionMs / 1000 != _progressSecond) ||
            property == nameof(PlaybackSession.State) && !session.IsPlaying)
        {
            UpdateProgress();
        }
    }

    // The cover stands on the 16 dp margin of the pages above it.
    private static readonly Thickness CoverMargin = new(16, 0, 0, 0);

    private const double CoverSize = 44;
    private const double WideCoverSize = 56;

    // A wide bar has buttons of its own; only what a preview offers stays beside its name.
    private void ShowButtons()
    {
        _playPause.IsVisible = IsTinted;
        _next!.IsVisible = IsTinted || _model.Session.IsPreview;
    }

    /// <summary>
    /// Raised when the owner pressed the name of the artist in the bar of a wide window.
    /// </summary>
    internal event Action? ArtistRequested;

    private void ShowTrackMenu()
    {
        ExpandSwipe.Cancel();
        Swipe.Cancel();
        _model.ShowMenu();
    }

    // In a preview the cover is a placeholder, «Скачать» takes the place of «следующий» and «Закрыть превью» appears.
    private void ShowPreview(bool preview)
    {
        _badge.Text = _model.PreviewLabel;
        if (_previewShown == preview)
            return;
        _previewShown = preview;
        ActionMarker.Set(_open, preview ? null : ShellTexts.Expand);
        _open.MenuRequested -= ShowTrackMenu;
        if (_model.HasMenu && !preview) _open.MenuRequested += ShowTrackMenu;
        _badge.IsVisible = preview;
        _close.IsVisible = preview;
        if (_next is { } next)
        {
            next.Content = new PmIcon { Text = preview ? Icons.Download : Icons.SkipNext };
            AutomationProperties.SetName(next, preview ? OnlineSearchTexts.Download : ShellTexts.Next);
        }
    }

    private void UpdateProgress()
    {
        _progressSecond = _model.Session.PositionMs / 1000;
        _progressScale.ScaleX = _model.Session.Progress;
    }
}
