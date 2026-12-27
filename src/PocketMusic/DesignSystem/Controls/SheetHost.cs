using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Controls.Platform;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace PocketMusic.DesignSystem.Controls;

/// <summary>
/// Displays a modal sheet, isolates its accessibility tree and restores focus on dismissal.
/// </summary>
public sealed class SheetHost : Grid
{
    private readonly Border background = new();
    private Grid? overlay;
    private BottomSheet? sheet;
    private InputElement? invoker;
    private InputElement? back;
    private TopLevel? top;
    private double systemInset;
    private double keyboardInset;
    private Thickness safeArea;

    // Where the pointer was pressed last: a menu of a computer opens there. A key in between means there is no such place.
    private Point? pointer;
    private const double MenuWidth = 320;
    private const double DialogWidth = 560;
    private const double PanelWidth = 400;
    private const double EdgeGap = 8;

    /// <summary>
    /// Gets a value indicating whether the host is a column of the page itself: its sheet fills it, and the rest of the window
    /// stays in reach.
    /// </summary>
    internal bool IsDocked { get; init; }

    /// <summary>
    /// Gets a value indicating whether sheets are menus, windows and columns of a computer here, not sheets at the bottom edge.
    /// </summary>
    internal bool Floats => IsDocked || !HostFeatures.Current.IsPhone && Bounds.Width >= Shell.ShellView.WideFrom;

    /// <summary>
    /// Gets or sets the content displayed beneath the modal layer.
    /// </summary>
    public Control? Page { get => background.Child; set => background.Child = value; }

    /// <summary>
    /// Indicates whether the host has an active modal sheet.
    /// </summary>
    public bool IsOpen => sheet != null;

    /// <summary>
    /// Gets the open sheet.
    /// </summary>
    public BottomSheet? Current => sheet;

    /// <summary>
    /// Gets or sets the bottom area reserved for the keyboard or system UI.
    /// </summary>
    public double BottomInset { get => systemInset; set { systemInset = value; Fit(); } }

    /// <summary>
    /// Gets or sets the keyboard height known to the host; the larger of it and the input pane's lifts the sheet.
    /// </summary>
    public double KeyboardInset { get => keyboardInset; set { keyboardInset = value; Fit(); } }

    /// <summary>
    /// Gets or sets the safe area: the sheet keeps its content clear of the cutout at the sides and of the status bar.
    /// </summary>
    public Thickness SafeArea { get => safeArea; set { safeArea = value; Fit(); } }

    /// <summary>
    /// Creates the page layer and observes changes in the available viewport.
    /// </summary>
    public SheetHost()
    {
        Children.Add(background);
        if (!HostFeatures.Current.IsPhone)
        {
            AddHandler(PointerPressedEvent, (_, e) => pointer = e.GetPosition(this), RoutingStrategies.Tunnel, handledEventsToo: true);
            AddHandler(KeyDownEvent, (_, _) => pointer = null, RoutingStrategies.Tunnel, handledEventsToo: true);
        }

        SizeChanged += (_, _) => Fit();
        AttachedToVisualTree += (_, _) =>
        {
            top = TopLevel.GetTopLevel(this);
            if (top?.InputPane is { } pane) pane.StateChanged += KeyboardChanged;
        };
        DetachedFromVisualTree += (_, _) =>
        {
            if (top?.InputPane is { } pane) pane.StateChanged -= KeyboardChanged;
            top = null;
        };
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new ModalPeer(this);

    private sealed class ModalPeer(SheetHost host) : ControlAutomationPeer(host)
    {
        protected override IReadOnlyList<AutomationPeer> GetChildrenCore() =>
            [CreatePeerForElement(host.sheet is { } active ? active : host.background)];
        internal void Refresh() => InvalidateChildren();
    }

    private void UpdateAccessibleChildren() => (ControlAutomationPeer.FromElement(this) as ModalPeer)?.Refresh();

    private void KeyboardChanged(object? sender, InputPaneStateEventArgs e) => Fit();
    private void Fit()
    {
        if (sheet == null) return;
        if (sheet.IsFloating)
        {
            FitFloating(sheet);
            return;
        }

        // The keyboard lifts the sheet. The navigation bar does not: the surface of the sheet reaches the bottom edge of the
        // window and the inset is padding inside it, so no band of the shade shows under the sheet. Unless the app asked to draw
        // behind the bars, Avalonia already keeps its content above them while the safe area still reports the bar: counting it
        // again leaves an empty band in the sheet (Android 15+ reports the window as edge to edge either way).
        var keyboard = Math.Max(keyboardInset, top?.InputPane?.OccludedRect.Height ?? 0);
        var behindBar = top?.InsetsManager?.DisplayEdgeToEdgePreference == true;
        var inset = keyboard > 0 ? 0 : Math.Max(systemInset, behindBar ? top!.InsetsManager!.SafeAreaPadding.Bottom : 0);
        // Reserve this space in arrange as well as measure. A stretched sheet can otherwise be centered
        // in the original slot when its maximum height is smaller than the slot.
        var topInset = safeArea.Top + 8;
        sheet.Margin = new Thickness(0, topInset, 0, keyboard);
        sheet.Padding = new Thickness(BottomSheet.Inset, 8, BottomSheet.Inset, 8 + inset);
        sheet.MaxHeight = Math.Max(0, (Bounds.Height - keyboard) * (sheet.FullHeight ? 1 : .9));
        sheet.Padding = new Thickness(sheet.Padding.Left + safeArea.Left, sheet.Padding.Top, sheet.Padding.Right + safeArea.Right, sheet.Padding.Bottom);
        sheet.MaxHeight = Math.Min(sheet.MaxHeight, Math.Max(0, Bounds.Height - keyboard - topInset));
    }

    private void FitFloating(BottomSheet shown)
    {
        var height = Math.Max(0, Bounds.Height - 2 * EdgeGap);
        if (IsDocked || shown.Kind == SheetKind.Panel)
        {
            shown.HorizontalAlignment = IsDocked ? HorizontalAlignment.Stretch : HorizontalAlignment.Right;
            shown.VerticalAlignment = VerticalAlignment.Stretch;
            shown.Width = IsDocked ? double.NaN : PanelWidth;
            shown.MaxWidth = double.PositiveInfinity;
            shown.Padding = new Thickness(BottomSheet.Inset);
            return;
        }

        if (shown.Kind == SheetKind.Dialog)
        {
            shown.HorizontalAlignment = HorizontalAlignment.Center;
            shown.VerticalAlignment = VerticalAlignment.Center;
            shown.Width = Math.Min(DialogWidth, Math.Max(0, Bounds.Width - 2 * EdgeGap));
            shown.MaxHeight = Bounds.Height * .85;
            shown.Padding = new Thickness(24, 20);
            return;
        }

        shown.HorizontalAlignment = HorizontalAlignment.Left;
        shown.VerticalAlignment = VerticalAlignment.Top;
        shown.Width = MenuWidth;
        shown.MaxHeight = height;
        shown.Padding = new Thickness(BottomSheet.Inset, 10, BottomSheet.Inset, 6);
        shown.Margin = default;
        shown.Measure(new Size(Bounds.Width, height));
        var size = shown.DesiredSize;
        var at = menuAt ?? new Point((Bounds.Width - size.Width) / 2, (Bounds.Height - size.Height) / 2);
        // Down and to the right of the pointer, as everywhere on a computer; up or to the left of it where there is no room.
        var x = at.X + size.Width + EdgeGap > Bounds.Width ? at.X - size.Width : at.X;
        var y = at.Y + size.Height + EdgeGap > Bounds.Height ? at.Y - size.Height : at.Y;
        shown.Margin = new Thickness(
            Math.Clamp(x, EdgeGap, Math.Max(EdgeGap, Bounds.Width - size.Width - EdgeGap)),
            Math.Clamp(y, EdgeGap, Math.Max(EdgeGap, Bounds.Height - size.Height - EdgeGap)), 0, 0);
    }

    private Point? menuAt;

    // A menu asked for with a key opens under the control that has the focus.
    private Point? MenuPlace() => pointer ?? (invoker is Visual { Bounds.Height: > 0 } visual
        ? visual.TranslatePoint(new Point(0, visual.Bounds.Height), this) : null);

    /// <summary>
    /// Opens the sheet and remembers the invoking element for focus restoration.
    /// </summary>
    public void Show(BottomSheet value, InputElement? source = null)
    {
        if (IsOpen && !TryCloseTop()) return;
        var focused = top?.FocusManager?.GetFocusedElement() as InputElement;
        invoker = source ?? focused;
        // A row that opens its menu takes no focus itself: it goes back to the button of the row that had it, or to its first one.
        back = invoker is not { Focusable: false } row ? invoker
            : focused is not null && row.IsVisualAncestorOf(focused) ? focused
            : row.GetVisualDescendants().OfType<InputElement>().FirstOrDefault(part => part is { Focusable: true, IsEffectivelyVisible: true, IsEffectivelyEnabled: true });
        sheet = value;
        if (Floats)
        {
            menuAt = MenuPlace();
            sheet.Float();
        }

        background.IsHitTestVisible = false;
        AutomationProperties.SetAccessibilityView(background, AccessibilityView.Raw);
        // A menu leaves the page as bright as it was; only what takes the owner away from the page dims it.
        var dims = !IsDocked && !(sheet.IsFloating && sheet.Kind == SheetKind.Menu);
        var shade = new Border { Background = dims ? new SolidColorBrush(Color.FromArgb(128, 0, 0, 0)) : Brushes.Transparent };
        shade.PointerPressed += (_, e) => { e.Handled = true; TryCloseTop(); };
        overlay = new Grid { Children = { shade, sheet } };
        // A touch on the shade closes the sheet when the finger lifts. A back gesture that starts over the shade belongs to the
        // system: Android takes the touch back (the capture is lost) and the gesture closes exactly one layer, not two.
        var tapArea = new Border { Name = "SheetShadeTapArea", Background = Brushes.Transparent };
        var pressed = false;
        tapArea.PointerPressed += (_, e) => { e.Handled = true; pressed = true; };
        tapArea.PointerCaptureLost += (_, _) => pressed = false;
        tapArea.PointerReleased += (_, e) =>
        {
            e.Handled = true;
            var tap = pressed && tapArea.Bounds.Contains(e.GetPosition(tapArea.Parent as Visual));
            pressed = false;
            if (tap) TryCloseTop();
        };
        overlay.Children.Insert(1, tapArea);
        Children.Add(overlay);
        sheet.DismissRequested += Close;
        Fit();
        UpdateAccessibleChildren();
        (sheet.Header.IsVisible ? sheet.Header : sheet).Focus();
        sheet.UpdateLayout();
        var duration = Ui.Animations ? Motion.Motion.Medium : Motion.Motion.Reduced;
        Motion.Motion.Animate(shade, "Opacity", duration, 0, 1);
        if (Ui.Animations && !sheet.IsFloating) Motion.Motion.SlideY(sheet, duration, sheet.Bounds.Height, 0);
        else Motion.Motion.Animate(sheet, "Opacity", duration, 0, 1);
    }

    private void Close() => TryCloseTop();

    /// <summary>
    /// Raised after a sheet was closed by any means: its own gesture, a touch on the shade, <see cref="TryCloseTop"/>. Whoever keeps
    /// the state of a sheet in a view model uses it to keep that state true.
    /// </summary>
    public event Action<BottomSheet>? Closed;

    /// <summary>
    /// Dismisses the current sheet and reports whether it handled the request.
    /// </summary>
    public bool TryCloseTop()
    {
        if (sheet == null || overlay == null || !sheet.IsEnabled) return false;
        var closing = overlay;
        var closedSheet = sheet;
        var offset = sheet.TakeDismissOffset();
        var duration = !Ui.Animations ? Motion.Motion.Reduced : offset > 0 ? DownwardSwipe.ExitDuration : Motion.Motion.Exit;
        if (Ui.Animations || offset == 0) sheet.Swipe.Reset();
        if (Ui.Animations && !sheet.IsFloating) Motion.Motion.SlideY(sheet, duration, offset, sheet.Bounds.Height);
        Motion.Motion.Animate(closing, "Opacity", duration, 1, 0);
        closing.IsHitTestVisible = false;
        closing.IsEnabled = false;
        AutomationProperties.SetAccessibilityView(closing, AccessibilityView.Raw);
        sheet.DismissRequested -= Close;
        sheet = null; overlay = null;
        background.IsHitTestVisible = true;
        AutomationProperties.SetAccessibilityView(background, AccessibilityView.Default);
        UpdateAccessibleChildren();
        back?.Focus(); back = null; invoker = null;
        Avalonia.Threading.DispatcherTimer.RunOnce(() =>
        {
            Children.Remove(closing);
            closedSheet.Swipe.Reset();
        }, duration);
        Closed?.Invoke(closedSheet);
        return true;
    }
}
