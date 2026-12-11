using System.Diagnostics;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using PocketMusic.Core.Presentation;
using PocketMusic.Core.Presentation.Color;
using PocketMusic.DesignSystem.Controls;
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
    private readonly Button _close;
    private Button? _next;
    private readonly PlayPauseButton _playPause = new() { Name = "MiniPlayPause" };
    private readonly Border _progress = new() { Name = "MiniProgress", Height = 2, HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly ScaleTransform _progressScale = new(0, 1);
    private readonly TextBlock _increment = new() { Name = "MiniIncrement", IsVisible = false, VerticalAlignment = VerticalAlignment.Center };
    private readonly LongPressTracker _hold = new(Ui.Service<HostAppearance>()?.LongPressTimeout() ?? TimeSpan.FromMilliseconds(400));
    private DispatcherTimer? _holdTimer;
    private long _pressedAt;
    private bool _held;
    private TrackSwipe? _entering;
    private int _incrementVersion;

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

        var open = new Button
        {
            Name = "MiniOpen",

            // The cover stands on the 16 dp margin of the pages above it.
            Padding = new Thickness(16, 0, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        open.Classes.AddRange(["flat", "text"]);
        var text = new Grid { Children = { _line, _increment } };
        var content = new Grid { ColumnDefinitions = new("Auto,*"), ColumnSpacing = 12 };
        content.Place(_cover, 0);
        content.Place(text, 1);
        open.Content = content;
        Swipe = new SwipeGesture(open, text);

        // One gesture wins a pointer sequence: a swipe that took the pointer ends the long press, a long press that fired ends
        // the swipe.
        Swipe.Engaged += StopHold;
        Swipe.Swiped += swipe =>
        {
            _entering = swipe;
            _model.Swiped(swipe == TrackSwipe.Next);

            // Without a new track (the end of the queue) the title comes back anyway.
            DispatcherTimer.RunOnce(() => Enter(), DesignSystem.Motion.Motion.Long);
        };
        open.Click += (_, _) =>
        {
            if (!Swipe.ConsumeClick() && !_held)
            {
                _model.Open();
            }

            _held = false;
        };
        // A long press is timed like the one of the track rows of the design system: the system timeout, cancelled by movement.
        open.AddHandler(PointerPressedEvent, OnPressed, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        open.AddHandler(PointerMovedEvent, OnMoved, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        open.AddHandler(PointerReleasedEvent, (_, _) => StopHold(), Avalonia.Interactivity.RoutingStrategies.Tunnel);
        open.AddHandler(PointerCaptureLostEvent, (_, _) => StopHold(), Avalonia.Interactivity.RoutingStrategies.Bubble);
        OpenButton = open;

        _playPause.Click += (_, _) =>
        {
            _model.PlayPause();
            _playPause.Playing = _model.Session.IsPlaying;
        };
        var next = Ui.IconButton(Icons.SkipNext, ShellTexts.Next, _model.Next);
        next.Name = "MiniNext";
        _next = next;
        _close = Ui.IconButton(Icons.Close, OnlineSearchTexts.ClosePreview, _model.ClosePreview);
        _close.Name = "MiniClosePreview";
        _close.IsVisible = false;

        var row = new Grid { ColumnDefinitions = new("*,Auto,Auto,Auto"), Margin = new Thickness(0, 0, 4, 0) };
        row.Place(open, 0);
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
    public Button OpenButton { get; }

    /// <summary>
    /// Gets the swipe over the title.
    /// </summary>
    internal SwipeGesture Swipe { get; }

    /// <summary>
    /// Mixes <c>surface1</c> with 12 % of the accent; the change runs 400 ms.
    /// </summary>
    public void UpdateTint()
    {
        if (this.TryFindResource("Surface1", ActualThemeVariant, out var surface) && surface is ISolidColorBrush s
            && this.TryFindResource("Accent", ActualThemeVariant, out var accent) && accent is ISolidColorBrush a)
        {
            var mixed = MiniPlayerTint.Of(ToRgb(s.Color), ToRgb(a.Color));
            Background = new SolidColorBrush(Color.FromRgb(Byte(mixed.R), Byte(mixed.G), Byte(mixed.B)));
        }
    }

    private TimeSpan HoldElapsed => Stopwatch.GetElapsedTime(_pressedAt);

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

    private void OnPressed(object? sender, PointerPressedEventArgs e)
    {
        _held = false;
        if (!_model.HasMenu || !e.GetCurrentPoint(OpenButton).Properties.IsLeftButtonPressed)
        {
            return;
        }

        var point = e.GetPosition(OpenButton);
        _pressedAt = Stopwatch.GetTimestamp();
        _hold.Start(point.X, point.Y, HoldElapsed);
        if (_holdTimer is null)
        {
            _holdTimer = new DispatcherTimer();
            _holdTimer.Tick += OnHoldTick;
        }

        _holdTimer.Interval = Ui.Service<HostAppearance>()?.LongPressTimeout() ?? TimeSpan.FromMilliseconds(400);
        _holdTimer.Start();
    }

    private void OnMoved(object? sender, PointerEventArgs e)
    {
        if (!_hold.Pending)
        {
            return;
        }

        var point = e.GetPosition(OpenButton);
        _hold.Move(point.X, point.Y);
        if (!_hold.Pending)
        {
            _holdTimer?.Stop();
        }
    }

    private void OnHoldTick(object? sender, EventArgs e)
    {
        if (_hold.Poll(HoldElapsed))
        {
            _holdTimer?.Stop();
            _held = true;
            Swipe.Cancel();
            _model.ShowMenu();
        }
        else if (_hold.Pending)
        {
            _holdTimer!.Interval = TimeSpan.FromMilliseconds(1);
        }
        else
        {
            _holdTimer?.Stop();
        }
    }

    private void StopHold()
    {
        _hold.Cancel();
        _holdTimer?.Stop();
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
            _artist.Text = session.Artist;
            _artist.IsVisible = !string.IsNullOrEmpty(session.Artist);
            ShowPreview(session.IsPreview);
            if (_playPause.Playing != session.IsPlaying)
            {
                _playPause.Playing = session.IsPlaying;
            }

            AutomationProperties.SetName(OpenButton, _model.AccessibleName);
        }

        if (property is null or nameof(PlaybackSession.Cover))
        {
            // An album without a cover: the 44 dp slot takes the small shared picture, not the full one of «Сейчас играет».
            _cover.Fallback = session.CoverPlaceholder;
            _cover.Source = session.CoverPlaceholder is null ? session.Cover : null;
        }

        if (property is null or nameof(PlaybackSession.PositionMs) or nameof(PlaybackSession.Current))
        {
            UpdateProgress();
        }
    }

    // In a preview the cover is a placeholder, «Скачать» takes the place of «следующий» and «Закрыть превью» appears.
    private void ShowPreview(bool preview)
    {
        _badge.IsVisible = preview;
        _badge.Text = _model.PreviewLabel;
        _close.IsVisible = preview;
        if (_next is { } next)
        {
            next.Content = new PmIcon { Text = preview ? Icons.Download : Icons.SkipNext };
            AutomationProperties.SetName(next, preview ? OnlineSearchTexts.Download : ShellTexts.Next);
        }
    }

    private void UpdateProgress()
    {
        _progressScale.ScaleX = _model.Session.Progress;
    }
}
