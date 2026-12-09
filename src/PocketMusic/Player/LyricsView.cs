using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Shell;
using PocketMusic.Texts;

namespace PocketMusic.Player;

/// <summary>
/// The full-screen lyrics over «Сейчас играет». Synced lyrics highlight the current line and keep it at a third of the height.
/// </summary>
public sealed class LyricsView : Grid
{
    /// <summary>
    /// How long the scroll to the current line runs.
    /// </summary>
    public static readonly TimeSpan FollowDuration = TimeSpan.FromMilliseconds(300);

    private readonly LyricsViewModel _model;
    private readonly ScrollViewer _scroll = new() { Name = "LyricsScroll" };
    private readonly StackPanel _lines = new() { Name = "LyricsLines", Spacing = 8, Margin = new Thickness(24, 16) };
    private readonly Button _return;
    private readonly Button _share;
    private int _shownCurrent = -1;

    /// <summary>
    /// Creates the page.
    /// </summary>
    /// <param name="model">
    /// The lyrics.
    /// </param>
    /// <param name="close">
    /// Closes the page.
    /// </param>
    public LyricsView(LyricsViewModel model, Action close)
    {
        _model = model;
        Name = "Lyrics";
        DataContext = model;
        RowDefinitions = new("Auto,*");
        Background = new SolidColorBrush(Color.FromRgb(11, 12, 15));

        var back = Ui.IconButton(Icons.KeyboardArrowDown, ShellTexts.Collapse, close);
        back.Name = "LyricsClose";
        var title = Ui.Text(ShellTexts.Lyrics, "Title2");
        AutomationProperties.SetHeadingLevel(title, 1);
        _share = Ui.IconButton(Icons.Share, ShellTexts.Share, () => model.Share());
        _share.Name = "LyricsShare";
        _share.IsVisible = false;
        var header = new Grid { ColumnDefinitions = new("Auto,*,Auto"), ColumnSpacing = 8, Margin = new Thickness(4, 0) };
        header.Place(back, 0);
        header.Place(title, 1);
        header.Place(_share, 2);
        this.Place(header, 0);

        _scroll.Content = _lines;

        // The whole gesture is manual: following stops while the finger is down and the three seconds start when it lifts.
        _scroll.AddHandler(PointerPressedEvent, (_, _) => Manual(model.GestureStarted), RoutingStrategies.Tunnel, true);
        _scroll.AddHandler(PointerReleasedEvent, (_, _) => Manual(model.ScrolledByHand), RoutingStrategies.Tunnel, true);
        _scroll.AddHandler(PointerCaptureLostEvent, (_, _) => Manual(model.ScrolledByHand), RoutingStrategies.Tunnel | RoutingStrategies.Bubble, true);
        _scroll.AddHandler(PointerWheelChangedEvent, (_, _) => Manual(model.ScrolledByHand), RoutingStrategies.Tunnel);
        _scroll.SizeChanged += (_, _) => Pad();
        _scroll.VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Hidden;
        this.Place(_scroll, 0, 1);

        // The lines fade out under the header and at the bottom edge instead of running flush into them.
        this.Place(Fade("LyricsFadeTop", VerticalAlignment.Top), 0, 1);
        this.Place(Fade("LyricsFadeBottom", VerticalAlignment.Bottom), 0, 1);

        _return = Ui.Button(ShellTexts.ReturnToLine, model.Return, "secondary");
        _return.Name = "LyricsReturn";
        _return.HorizontalAlignment = HorizontalAlignment.Center;
        _return.VerticalAlignment = VerticalAlignment.Bottom;
        _return.Margin = new Thickness(0, 0, 0, 24);
        _return.IsVisible = false;
        AutomationProperties.SetName(_return, ShellTexts.ReturnToLine);
        this.Place(_return, 0, 1);

        BuildLines();
        ViewLifetime.Observe(this, model, OnModelChanged);
        SizeChanged += (_, _) => Follow(false);
        DetachedFromVisualTree += (_, _) => StopTween();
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
    /// Keeps the content inside the safe area.
    /// </summary>
    /// <param name="insets">
    /// The safe area.
    /// </param>
    public void SetInsets(Thickness insets)
    {
        Margin = default;
        Children[0].Margin = new Thickness(insets.Left, insets.Top, insets.Right, 0);
        _scroll.Margin = new Thickness(insets.Left, 0, insets.Right, insets.Bottom);
        foreach (var fade in Children.OfType<Border>().Where(child => child.Name?.StartsWith("LyricsFade", StringComparison.Ordinal) == true))
        {
            fade.Margin = fade.VerticalAlignment == VerticalAlignment.Bottom ? new Thickness(0, 0, 0, insets.Bottom) : default;
        }
    }

    private static Border Fade(string name, VerticalAlignment edge)
    {
        var page = Color.FromRgb(11, 12, 15);
        var top = edge == VerticalAlignment.Top;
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
                    new GradientStop(top ? page : Color.FromArgb(0, 11, 12, 15), 0),
                    new GradientStop(top ? Color.FromArgb(0, 11, 12, 15) : page, 1),
                ],
            },
        };
    }

    private void BuildLines()
    {
        if (!_model.IsSynced)
        {
            var text = new TextBlock
            {
                Name = "LyricsPlain",
                Text = string.Join('\n', _model.Lines.Select(line => line.Text)),
                TextWrapping = TextWrapping.Wrap,
                Foreground = Brushes.White,
            };
            text.Classes.Add("TextBody");
            _lines.Children.Add(text);
            return;
        }

        for (var i = 0; i < _model.Lines.Count; i++)
        {
            var index = i;
            var label = new TextBlock { Text = _model.Lines[i].Text, TextWrapping = TextWrapping.Wrap };
            label.Classes.Add("TextBody");
            var line = new Button
            {
                Name = "LyricsLine" + i,
                Content = label,
                Padding = new Thickness(0, 4),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
            };
            line.Classes.AddRange(["flat", "text"]);
            line.Click += (_, _) =>
            {
                if (_held)
                {
                    _held = false;
                    return;
                }

                _model.Tap(index);
                UpdateSelection();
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
                if (_model.SelectedCount == 0)
                {
                    _model.StartSelection(index);
                }
                else
                {
                    _model.Extend(index);
                }

                UpdateSelection();
            };
            AutomationProperties.SetName(line, _model.Lines[i].Text);
            _lines.Children.Add(line);
        }

        UpdateLines();
    }

    private bool _held;
    /// <summary>
    /// The height of the fades at the edges of the lines.
    /// </summary>
    internal const double FadeHeight = 32;

    private int _followVersion;
    private DispatcherTimer? _tween;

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
    /// Scrolls to a line, over <see cref="FollowDuration"/> with an ease-out when animated. The motion is the page's own, so a
    /// finger stops it where it is.
    /// </summary>
    /// <param name="target">
    /// The offset.
    /// </param>
    /// <param name="animate">
    /// Whether the scroll runs over time.
    /// </param>
    private void ScrollTo(double target, bool animate)
    {
        StopTween();
        var from = _scroll.Offset.Y;
        if (!animate || Math.Abs(target - from) < .5)
        {
            _scroll.Offset = new Vector(0, target);
            return;
        }

        var started = System.Diagnostics.Stopwatch.StartNew();
        _tween = new DispatcherTimer(TimeSpan.FromMilliseconds(16), DispatcherPriority.Render, (_, _) =>
        {
            var t = Math.Min(1, started.Elapsed / FollowDuration);
            _scroll.Offset = new Vector(0, from + (target - from) * (1 - Math.Pow(1 - t, 3)));
            if (t >= 1)
            {
                StopTween();
            }
        });
        _tween.Start();
    }

    private void StopTween()
    {
        _tween?.Stop();
        _tween = null;
    }

    /// <summary>
    /// Room above the first line and below the last, so that each can stand at a third of the height.
    /// </summary>
    private void Pad()
    {
        var height = _scroll.Bounds.Height;
        if (!_model.IsSynced || height <= 0)
        {
            return;
        }

        _lines.Margin = new Thickness(24, height / 3, 24, height * 2 / 3);
        Follow(false);
    }

    private void OnModelChanged(string? property)
    {
        if (property is null or nameof(LyricsViewModel.ShowReturn))
        {
            _return.IsVisible = _model.ShowReturn;
            if (!_model.ShowReturn)
            {
                Follow(true);
            }
        }

        if (property is null or nameof(LyricsViewModel.CurrentIndex))
        {
            UpdateLines();
            Follow(true);
        }

        if (property is null or nameof(LyricsViewModel.SelectedCount))
        {
            UpdateSelection();
        }
    }

    /// <summary>
    /// The current line in <c>title2</c> at full brightness, the others muted but readable.
    /// </summary>
    private void UpdateLines()
    {
        if (!_model.IsSynced)
        {
            return;
        }

        for (var i = 0; i < _lines.Children.Count; i++)
        {
            if (_lines.Children[i] is not Button { Content: TextBlock label })
            {
                continue;
            }

            var current = i == _model.CurrentIndex;
            label.Classes.Set("TextTitle2", current);
            label.Classes.Set("TextBody", !current);
            label.Foreground = current ? Brushes.White : new SolidColorBrush(Color.FromRgb(0xA9, 0xAF, 0xBA));
        }
    }

    private void UpdateSelection()
    {
        _share.IsVisible = _model.SelectedCount > 0;
        for (var i = 0; i < _lines.Children.Count; i++)
        {
            if (_lines.Children[i] is Button line)
            {
                line.Background = _model.IsSelected(i) ? new SolidColorBrush(Color.FromArgb(64, 0x8A, 0xB4, 0xFF)) : Brushes.Transparent;
            }
        }
    }

    /// <summary>
    /// Scrolls so the current line stands at a third of the height.
    /// </summary>
    /// <param name="animate">
    /// Whether the scroll runs 300 ms.
    /// </param>
    private void Follow(bool animate)
    {
        if (!_model.IsSynced || !_model.Follow.IsFollowing || _model.CurrentIndex < 0 || _model.CurrentIndex >= _lines.Children.Count)
        {
            return;
        }

        var version = ++_followVersion;
        Dispatcher.UIThread.Post(() =>
        {
            // A manual scroll that started after this follow was queued wins.
            if (version != _followVersion || !_model.Follow.IsFollowing || _model.CurrentIndex < 0 || _model.CurrentIndex >= _lines.Children.Count)
            {
                return;
            }

            var line = _lines.Children[_model.CurrentIndex];
            var top = line.TranslatePoint(default, _lines)?.Y ?? 0;
            var target = Math.Max(0, top + _lines.Margin.Top + line.Bounds.Height / 2 - _scroll.Viewport.Height / 3);
            target = Math.Min(target, Math.Max(0, _scroll.Extent.Height - _scroll.Viewport.Height));
            ScrollTo(target, animate && Ui.Animations && _shownCurrent >= 0);
            _shownCurrent = _model.CurrentIndex;
        }, DispatcherPriority.Loaded);
    }
}
