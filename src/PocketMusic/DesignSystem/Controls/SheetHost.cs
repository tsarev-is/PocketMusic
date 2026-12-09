using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Controls.Platform;
using Avalonia.Input;
using Avalonia.Media;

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
    private TopLevel? top;
    private double systemInset;

    /// <summary>
    /// Gets or sets the content displayed beneath the modal layer.
    /// </summary>
    public Control? Page { get => background.Child; set => background.Child = value; }

    /// <summary>
    /// Indicates whether the host has an active modal sheet.
    /// </summary>
    public bool IsOpen => sheet != null;

    /// <summary>
    /// Gets or sets the bottom area reserved for the keyboard or system UI.
    /// </summary>
    public double BottomInset { get => systemInset; set { systemInset = value; Fit(); } }

    /// <summary>
    /// Creates the page layer and observes changes in the available viewport.
    /// </summary>
    public SheetHost()
    {
        Children.Add(background);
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
        var bottom = Math.Max(systemInset, Math.Max(top?.InsetsManager?.SafeAreaPadding.Bottom ?? 0, top?.InputPane?.OccludedRect.Height ?? 0));
        sheet.Margin = new Thickness(0, 0, 0, bottom);
        sheet.MaxHeight = Math.Max(0, (Bounds.Height - bottom) * .9);
    }

    /// <summary>
    /// Opens the sheet and remembers the invoking element for focus restoration.
    /// </summary>
    public void Show(BottomSheet value, InputElement? source = null)
    {
        TryCloseTop();
        invoker = source ?? top?.FocusManager?.GetFocusedElement() as InputElement;
        sheet = value;
        background.IsHitTestVisible = false;
        AutomationProperties.SetAccessibilityView(background, AccessibilityView.Raw);
        var shade = new Border { Background = new SolidColorBrush(Color.FromArgb(128, 0, 0, 0)) };
        shade.PointerPressed += (_, e) => { e.Handled = true; TryCloseTop(); };
        overlay = new Grid { Children = { shade, sheet } };
        Children.Add(overlay);
        sheet.DismissRequested += Close;
        Fit();
        UpdateAccessibleChildren();
        sheet.Header.Focus();
        sheet.UpdateLayout();
        var duration = Ui.Animations ? Motion.Motion.Medium : Motion.Motion.Reduced;
        Motion.Motion.Animate(shade, "Opacity", duration, 0, 1);
        if (Ui.Animations) Slide(sheet, duration, true);
        else Motion.Motion.Animate(sheet, "Opacity", duration, 0, 1);
    }

    private static void Slide(BottomSheet target, TimeSpan duration, bool enter)
    {
        var height = (float)target.Bounds.Height;
        Motion.Motion.SlideY(target, duration, enter ? height : 0, enter ? 0 : height);
    }

    private void Close() => TryCloseTop();

    /// <summary>
    /// Dismisses the current sheet and reports whether it handled the request.
    /// </summary>
    public bool TryCloseTop()
    {
        if (sheet == null || overlay == null) return false;
        var closing = overlay;
        var duration = Ui.Animations ? Motion.Motion.Exit : Motion.Motion.Reduced;
        if (Ui.Animations) Slide(sheet, duration, false);
        Motion.Motion.Animate(closing, "Opacity", duration, 1, 0);
        closing.IsHitTestVisible = false;
        closing.IsEnabled = false;
        AutomationProperties.SetAccessibilityView(closing, AccessibilityView.Raw);
        sheet.DismissRequested -= Close;
        sheet = null; overlay = null;
        background.IsHitTestVisible = true;
        AutomationProperties.SetAccessibilityView(background, AccessibilityView.Default);
        UpdateAccessibleChildren();
        invoker?.Focus(); invoker = null;
        Avalonia.Threading.DispatcherTimer.RunOnce(() => Children.Remove(closing), duration);
        return true;
    }
}
