using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Threading;
using PocketMusic.Resources;

namespace PocketMusic.DesignSystem.Controls;

/// <summary>
/// Presents the active message above the navigation and playback surfaces.
/// </summary>
public sealed class SnackbarHost : Border
{
    // Room for the text and both buttons in one row.
    private const double RowWidth = 640;
    private readonly SnackbarQueue queue;
    private readonly bool floats = !HostFeatures.Current.IsPhone;
    private readonly TextBlock message = Ui.Text("");
    private readonly Button action;
    private readonly Button offer;
    private readonly Grid grid;
    private SnackbarMessage? shown;
    private Point? start;

    /// <summary>
    /// Connects the host to the message queue while attached to the visual tree.
    /// </summary>
    public SnackbarHost(SnackbarQueue queue)
    {
        this.queue = queue;
        SetSlot(0);
        if (floats)
        {
            // In a wide window a strip from edge to edge leaves its text far from the eye: the message is as wide as its text,
            // but a single word does not shrink it to a stub.
            HorizontalAlignment = HorizontalAlignment.Center;
            MinWidth = 360;
            MaxWidth = RowWidth;
        }

        VerticalAlignment = VerticalAlignment.Bottom;
        CornerRadius = new(12);
        Padding = new(16, 0, 8, 0);
        MinHeight = 48;
        this.Role(BackgroundProperty, "Surface2");
        // The inverse surface sets it apart by tone (the design system keeps shadows for the cover and the sheets): legible over a
        // page, the mini player and a sheet alike.
        this.Role(BackgroundProperty, "Surface.Inverse");
        message.Role(TextBlock.ForegroundProperty, "Text.Inverse");
        message.VerticalAlignment = VerticalAlignment.Center;
        // At a large font the message takes a second line rather than an ellipsis.
        message.MaxLines = 2;
        message.TextWrapping = Avalonia.Media.TextWrapping.Wrap;
        message.Margin = new(0, 8);
        AutomationProperties.SetLiveSetting(this, AutomationLiveSetting.Polite);
        action = Ui.Button("", () => { if (shown != null) queue.Activate(shown); });
        // A second action does not fit beside the undo at a large font: it takes a row of its own.
        offer = Ui.Button("", () => { if (shown != null) queue.ActivateOffer(shown); });
        offer.Classes.Add("text");
        offer.Role(Button.ForegroundProperty, "Accent.Inverse");
        offer.Name = "SnackbarOffer";
        offer.HorizontalAlignment = HorizontalAlignment.Right;
        // A long name in it ends with an ellipsis: the row does not grow, and the undo keeps its size.
        offer.ContentTemplate = new FuncDataTemplate<string>((text, _) => OfferLabel(text));
        // A message without a button is lower than the plate: it stands in its middle, not at its top.
        grid = new Grid { ColumnDefinitions = new("*,Auto"), RowDefinitions = new("Auto,Auto"), ColumnSpacing = 8, VerticalAlignment = VerticalAlignment.Center };
        grid.Place(message, 0); grid.Place(action, 1);
        Grid.SetRow(offer, 1);
        Grid.SetColumnSpan(offer, 2);
        action.Classes.Add("text");
        action.Role(Button.ForegroundProperty, "Accent.Inverse");
        action.Name = "SnackbarAction";
        Child = grid;
        AttachedToVisualTree += (_, _) => { queue.Changed += Changed; Changed(); };
        DetachedFromVisualTree += (_, _) => queue.Changed -= Changed;
        AddHandler(PointerPressedEvent, (_, e) => start = e.GetPosition(this), RoutingStrategies.Tunnel);
        AddHandler(PointerReleasedEvent, (_, e) =>
        {
            if (shown != null && start is { } origin && Math.Abs(e.GetPosition(this).X - origin.X) >= 48)
            { e.Handled = true; queue.Dismiss(shown); }
            start = null;
        }, RoutingStrategies.Tunnel);
        Changed();
    }

    /// <summary>
    /// Positions the message above the supplied bottom surfaces and system inset.
    /// </summary>
    public void SetSlot(double bottomPanelHeight, double miniPlayerHeight = 0, double systemInset = 0) =>
        Margin = new Thickness(8, 0, 8, (floats ? 16 : 8) + systemInset + bottomPanelHeight + miniPlayerHeight);

    private static TextBlock OfferLabel(string? text)
    {
        var label = Ui.Text(text ?? "");
        label.MaxLines = 1;
        label.TextWrapping = Avalonia.Media.TextWrapping.NoWrap;
        label.Role(TextBlock.ForegroundProperty, "Accent.Inverse");
        return label;
    }

    // A second row under a short text leaves a hole beside it: both buttons follow the text while the window has the room.
    private void Arrange(bool offers)
    {
        var inRow = offers && TopLevel.GetTopLevel(this) is { ClientSize.Width: >= RowWidth };
        grid.ColumnDefinitions = new(inRow ? "*,Auto,Auto" : "*,Auto");
        Grid.SetColumn(action, inRow ? 2 : 1);
        Grid.SetRow(offer, inRow ? 0 : 1);
        Grid.SetColumn(offer, inRow ? 1 : 0);
        Grid.SetColumnSpan(offer, inRow ? 1 : 2);
        offer.MaxWidth = inRow ? 300 : double.PositiveInfinity;
        message.HorizontalAlignment = action.IsVisible ? HorizontalAlignment.Left : HorizontalAlignment.Center;
    }

    private void Changed()
    {
        if (!Dispatcher.UIThread.CheckAccess()) { Dispatcher.UIThread.Post(Changed); return; }
        shown = queue.Current;
        IsVisible = shown != null;
        if (shown == null) return;
        message.Text = shown.Text;
        action.Content = shown.Operation != null ? Strings.Undo : shown.ActionLabel;
        action.IsVisible = shown.Operation != null || shown.Action != null;
        offer.Content = shown.ActionLabel;
        var offers = shown.Operation != null && shown.Action != null;
        if (offers != grid.Children.Contains(offer))
        {
            if (offers) grid.Children.Add(offer); else grid.Children.Remove(offer);
        }

        if (floats)
        {
            Arrange(offers);
        }

        AutomationProperties.SetName(this, shown.Text + (action.IsVisible ? ", " + action.Content : "") + (offers ? ", " + offer.Content : ""));
        UpdateLayout();
        var duration = Ui.Animations ? Motion.Motion.Short : Motion.Motion.Reduced;
        Motion.Motion.Animate(this, "Opacity", duration, 0, 1);
        if (Ui.Animations) Motion.Motion.SlideY(this, duration, 16, 0);
    }
}
