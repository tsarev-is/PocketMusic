using System.Diagnostics;
using Avalonia;
using Avalonia.Threading;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Presentation;
using PocketMusic.Core.Text;
using PocketMusic.Resources;

namespace PocketMusic.DesignSystem.Controls;

/// <summary>
/// Previews and commits a playback position and exposes accessible range adjustments.
/// </summary>
public sealed class SeekBar : StackPanel
{
    private readonly ScaleTransform fillScale = new(0, 1);
    private readonly SeekGesture gesture = new();
    private readonly TextBlock elapsed = Ui.Text("", "Caption"), preview = Ui.Text("", "Caption");
    private readonly Button label;
    private readonly Border fill = new(), thumb = new();
    private readonly RangeTrack track;
    private readonly IAppSettings settings;
    private double position, duration;
    private readonly Stopwatch lastPaint = new();
    private readonly DispatcherTimer positionTimer = new();
    private static readonly TimeSpan PlaybackInterval = TimeSpan.FromMilliseconds(250);
    private bool ownSeek;

    /// <summary>
    /// Raised with the committed playback position in seconds.
    /// </summary>
    public event Action<double>? SeekRequested;

    /// <summary>
    /// Gets or sets the system gesture areas, in window coordinates: a press there belongs to the system and the bar lets it go.
    /// </summary>
    public IGestureExclusion? Exclusion { get; set; }

    /// <summary>
    /// Gets or sets the maximum playback position in seconds.
    /// </summary>
    public double Duration
    {
        get => duration;
        set { duration = Math.Max(0, value); gesture.Cancel(); Position = position; }
    }

    /// <summary>
    /// Gets or sets the current playback position in seconds.
    /// </summary>
    public double Position
    {
        get => position;
        set
        {
            position = Math.Clamp(value, 0, duration);
            if (!lastPaint.IsRunning || lastPaint.Elapsed >= PlaybackInterval || TopLevel.GetTopLevel(this) == null)
                Draw();
            else if (!positionTimer.IsEnabled)
            {
                var wait = PlaybackInterval - lastPaint.Elapsed;
                if (wait <= TimeSpan.Zero) Draw();
                else { positionTimer.Interval = wait; positionTimer.Start(); }
            }
        }
    }

    /// <summary>
    /// Creates a seek bar using the host's time-label preference.
    /// </summary>
    public SeekBar() : this(Ui.Service<IAppSettings>() ?? new MemorySettings()) { }

    /// <summary>
    /// Creates a seek bar with the given preference store.
    /// </summary>
    public SeekBar(IAppSettings settings)
    {
        this.settings = settings;
        positionTimer.Tick += (_, _) => Draw();
        DetachedFromVisualTree += (_, _) => positionTimer.Stop();
        track = new RangeTrack(this) { Focusable = true, MinWidth = 48, MinHeight = 48, Background = Brushes.Transparent };
        AutomationProperties.SetLiveSetting(track, AutomationLiveSetting.Polite);
        var line = new Border { Height = 4, VerticalAlignment = VerticalAlignment.Center, CornerRadius = new(2) };
        line.Role(Border.BackgroundProperty, "Surface3");
        fill.Height = 4; fill.VerticalAlignment = VerticalAlignment.Center;
        fill.RenderTransformOrigin = new RelativePoint(0, .5, RelativeUnit.Relative);
        fill.RenderTransform = fillScale;
        fill.Role(Border.BackgroundProperty, "Accent");
        thumb.Width = thumb.Height = 16; thumb.CornerRadius = new(8);
        thumb.VerticalAlignment = VerticalAlignment.Center; thumb.HorizontalAlignment = HorizontalAlignment.Left;
        thumb.Role(Border.BackgroundProperty, "Accent");
        var bubble = new Border
        {
            Child = preview,
            Name = "PreviewBubble",
            CornerRadius = new(8),
            Padding = new Thickness(6, 1),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            RenderTransform = new TranslateTransform(0, -12)
        };
        bubble.Role(Border.BackgroundProperty, "Surface2");
        preview.VerticalAlignment = VerticalAlignment.Top;
        preview.HorizontalAlignment = HorizontalAlignment.Left;
        track.Children.AddRange([line, fill, thumb, bubble]);
        foreach (var child in track.Children) child.IsHitTestVisible = false;
        Children.Add(track);
        var labels = new Grid { ColumnDefinitions = new("*,Auto") };
        label = Ui.Button("", () =>
        {
            settings.Set("player.time_label", ShowTotal ? "remaining" : "total");
            Draw();
        });
        label.ContentTemplate = new Avalonia.Controls.Templates.FuncDataTemplate<string>((value, _) => Ui.Text(value, "Caption"));
        labels.Place(elapsed, 0); labels.Place(label, 1); Children.Add(labels);
        // The times stand 4 dp under the line, flush with its two ends. The line sits in the middle of the 48 dp track, so the row
        // reaches up into the track's lower half; the toggle keeps its 48 dp target with the text at its top right.
        labels.Margin = new Thickness(0, -(48 - 4) / 2 + 4, 0, 0);
        elapsed.VerticalAlignment = VerticalAlignment.Top;
        label.Padding = new Thickness(12, 0, 0, 0);
        label.MinHeight = 48;
        label.HorizontalAlignment = HorizontalAlignment.Right;
        label.HorizontalContentAlignment = HorizontalAlignment.Right;
        label.VerticalContentAlignment = VerticalAlignment.Top;
        label.Classes.Add("flat");
        // The slider speaks the position; the two times change every second and would only repeat it to the screen reader.
        AutomationProperties.SetAccessibilityView(elapsed, AccessibilityView.Raw);
        AutomationProperties.SetAccessibilityView(preview, AccessibilityView.Raw);
        AutomationProperties.SetName(label, Strings.SeekTimeToggle);
        // One text block for the toggle's whole life: a new one every second would tell the screen reader its subtree changed.
        label.ContentTemplate = new Avalonia.Controls.Templates.FuncDataTemplate<string>((_, _) =>
        {
            var text = Ui.Text("", "Caption");
            text.DataContextChanged += (_, _) => text.Text = text.DataContext as string;
            AutomationProperties.SetAccessibilityView(text, AccessibilityView.Raw);
            return text;
        }, supportsRecycling: true);
        // A new second changes the width of the digits; the reserved width keeps that from laying out the whole page again.
        elapsed.MinWidth = label.MinWidth = 72;
        track.SizeChanged += (_, _) => Draw();
        track.PointerEntered += (_, _) => { over = true; Draw(); };
        track.PointerExited += (_, _) => { over = false; Draw(); };
        times = labels;
        track.PointerPressed += (_, e) =>
        {
            if (Exclusion is { } zone && TopLevel.GetTopLevel(this) is { } window && e.GetPosition(window) is var start && zone.Contains(start.X, start.Y)) return;
            var p = e.GetPosition(track);
            gesture.Start(p.X, p.Y, track.Bounds.Width, duration);
            e.Pointer.Capture(track); track.Focus(); Draw(); e.Handled = true;
        };
        track.PointerMoved += (_, e) => Move(e);
        track.PointerReleased += (_, e) =>
        {
            Move(e);
            var chosen = gesture.Release();
            e.Pointer.Capture(null);
            if (chosen.HasValue) Request(chosen.Value);
            Draw();
        };
        track.PointerCaptureLost += (_, _) => { gesture.Cancel(); Draw(); };
        track.KeyDown += (_, e) =>
        {
            if (e.Key is Key.Left or Key.Right)
            { Request(position + (e.Key == Key.Right ? 10 : -10)); e.Handled = true; }
        };
        Draw();
    }

    // The pointer of a mouse rests on the bar: the thumb shows where to take it.
    private bool over;
    private readonly Grid times;

    /// <summary>
    /// Puts the two times at the ends of the line, in one low row: for the bar at the bottom of a wide window.
    /// </summary>
    internal void PlaceInLine()
    {
        Children.Clear();
        times.Children.Clear();
        times.ColumnDefinitions = new("Auto,*,Auto");
        times.ColumnSpacing = 8;
        times.Margin = default;
        times.Height = 24;
        times.Place(elapsed, 0);
        times.Place(track, 1);
        times.Place(label, 2);
        track.MinHeight = 24;
        elapsed.VerticalAlignment = VerticalAlignment.Center;
        elapsed.TextAlignment = TextAlignment.Right;
        elapsed.MinWidth = label.MinWidth = 48;
        label.MinHeight = 24;
        // A fill of the height of a button would stand around the small time: it answers the pointer as a link does.
        label.Classes.Remove("text");
        label.Classes.Remove("flat");
        label.Classes.Add("link");
        label.ClearValue(Button.PaddingProperty);
        label.HorizontalContentAlignment = HorizontalAlignment.Left;
        label.VerticalContentAlignment = VerticalAlignment.Center;
        Children.Add(times);
    }

    private bool ShowTotal => settings.Get("player.time_label") == "total";
    private void Move(PointerEventArgs e)
    {
        if (!gesture.Active) return;
        var p = e.GetPosition(track);
        if (gesture.Move(p.X, p.Y)) Ui.Service<IHaptics>()?.Perform(Haptic.Tick);
        Draw();
    }

    private void Request(double value)
    {
        var previous = position;
        var previousName = AutomationProperties.GetName(track);
        position = Math.Clamp(value, 0, duration);
        ownSeek = true;
        AutomationProperties.SetLiveSetting(track, AutomationLiveSetting.Polite);
        Draw();
        if (previous != position && ControlAutomationPeer.FromElement(track) is RangePeer peer)
        {
            peer.RaisePropertyChangedEvent(RangeValuePatternIdentifiers.ValueProperty, previous, position);
            // Android observes name changes on live regions for spoken position updates.
            peer.RaisePropertyChangedEvent(AutomationElementIdentifiers.NameProperty, previousName, AutomationProperties.GetName(track));
        }
        SeekRequested?.Invoke(Position);
    }

    private void Draw()
    {
        positionTimer.Stop();
        lastPaint.Restart();
        var time = TimeSpan.FromSeconds(gesture.Active ? gesture.Preview : position);
        var total = TimeSpan.FromSeconds(duration);
        elapsed.Text = preview.Text = TextFormat.TrackTime(time);
        label.Content = ShowTotal ? TextFormat.TrackTime(total) : TextFormat.RemainingTime(total - time);
        fillScale.ScaleX = duration > 0 ? time.TotalSeconds / duration : 0;
        var edge = track.Bounds.Width * fillScale.ScaleX;
        var bubble = (Border)preview.Parent!;
        bubble.IsVisible = gesture.Active;
        thumb.IsVisible = gesture.Active || over && !HostFeatures.Current.IsPhone && duration > 0;
        thumb.Margin = new(Math.Clamp(edge - 8, 0, Math.Max(0, track.Bounds.Width - 16)), 0, 0, 0);
        bubble.Margin = new(Math.Clamp(edge - bubble.DesiredSize.Width / 2, 0, Math.Max(0, track.Bounds.Width - bubble.DesiredSize.Width)), 0, 0, 0);
        // Refresh the accessible position with the label. Only an explicit seek is announced as a live update.
        if (!ownSeek && !gesture.Active)
            AutomationProperties.SetLiveSetting(track, AutomationLiveSetting.Off);
        ownSeek = false;
        var name = string.Format(Strings.SeekPosition, Strings.Seek, TextFormat.SpokenTime(time), TextFormat.SpokenTimeGenitive(total));
        if (AutomationProperties.GetName(track) != name)
            AutomationProperties.SetName(track, name);
    }

    private sealed class RangeTrack(SeekBar owner) : Grid
    {
        protected override AutomationPeer OnCreateAutomationPeer() => new RangePeer(this, owner);
    }

    private sealed class RangePeer(Control control, SeekBar owner) : ControlAutomationPeer(control), IRangeValueProvider, IScrollProvider
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Slider;
        public bool IsReadOnly => false;
        public double Minimum => 0;
        public double Maximum => owner.Duration;
        public double Value => owner.Position;
        public double SmallChange => 10;
        public double LargeChange => 10;
        public void SetValue(double value) => owner.Request(value);

        // Android exposes range metadata through RangeValue and TalkBack's adjustment
        // actions through ScrollForward / ScrollBackward on the same slider node.
        public bool HorizontallyScrollable => Maximum > Minimum;
        public double HorizontalScrollPercent => HorizontallyScrollable ? Value * 100 / Maximum : -1;
        public double HorizontalViewSize => 0;
        public bool VerticallyScrollable => false;
        public double VerticalScrollPercent => -1;
        public double VerticalViewSize => 100;

        public void Scroll(ScrollAmount horizontalAmount, ScrollAmount verticalAmount)
        {
            if (horizontalAmount is ScrollAmount.SmallIncrement or ScrollAmount.LargeIncrement) SetValue(Value + SmallChange);
            if (horizontalAmount is ScrollAmount.SmallDecrement or ScrollAmount.LargeDecrement) SetValue(Value - SmallChange);
        }

        public void SetScrollPercent(double horizontalPercent, double verticalPercent)
        {
            if (horizontalPercent >= 0) SetValue(Maximum * horizontalPercent / 100);
        }
    }
}
