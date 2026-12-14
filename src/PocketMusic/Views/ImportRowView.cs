using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Layout;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Shell;
using PocketMusic.ViewModels;

namespace PocketMusic.Views;

/// <summary>
/// One line of the «Импорт» sheet. The whole line does what its button says; a line with nothing to do is only read.
/// </summary>
internal sealed class ImportRowView : UserControl
{
    private readonly ImportRowViewModel _model;
    private readonly TextBlock _name = Ui.Text("");
    private readonly TextBlock _status = Ui.Paragraph("", "Caption");
    private readonly RowInfo _face;
    private readonly Button _retry;
    private readonly Button _open;
    private readonly ItemRow _row;

    internal ImportRowView(ImportRowViewModel model)
    {
        _model = model;
        _status.Role(TextBlock.ForegroundProperty, "Text.Secondary");
        _face = new RowInfo { Name = "RowText", VerticalAlignment = VerticalAlignment.Center, Child = new StackPanel { Children = { _name, _status } } };
        _retry = new LabelButton { Name = "RetryButton", Content = model.RetryText, Command = model.RetryCommand, Classes = { "text" } };
        _open = new LabelButton { Name = "OpenButton", Content = model.OpenText, Command = model.OpenCommand, Classes = { "text" } };
        AutomationProperties.SetName(_retry, model.RetryText);
        AutomationProperties.SetName(_open, model.OpenText);
        _row = new ItemRow(model.AccessibleName, () => model.ActivateCommand.Execute(null), _face,
            new Panel { Margin = new Thickness(8, 0, 0, 0), Children = { _retry, _open } });
        _row.Role(MinHeightProperty, "Size.TrackRow");
        Content = _row;
        Render();
        ViewLifetime.Observe(this, model, _ => Render());
    }

    private void Render()
    {
        _name.Text = _model.Name;
        _status.Text = _model.StatusText;
        _retry.IsVisible = _model.CanRetry;
        _open.IsVisible = _model.CanOpen;
        AutomationProperties.SetName(_row.Surface, _model.AccessibleName);
        AutomationProperties.SetName(_face, _model.AccessibleName);

        var acts = _model.CanActivate;
        var moveFocus = _row.Surface.IsVisible != acts && IsKeyboardFocusWithin;
        _row.Surface.IsVisible = acts;
        _face.Focusable = !acts;
        AutomationProperties.SetAccessibilityView(_face, acts ? AccessibilityView.Raw : AccessibilityView.Default);
        (ControlAutomationPeer.FromElement(this) as RowPeer)?.Refresh();
        if (moveFocus) (acts ? (Control)_row.Surface : _face).Focus();
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new RowPeer(this);

    /// <summary>
    /// The line reads as its surface and its button while it does something, otherwise as its texts.
    /// </summary>
    private sealed class RowPeer(ImportRowView line) : ControlAutomationPeer(line)
    {
        internal void Refresh() => InvalidateChildren();

        protected override IReadOnlyList<AutomationPeer> GetChildrenCore() => line._model.CanActivate
            ? [CreatePeerForElement(line._row.Surface), CreatePeerForElement(line._model.CanRetry ? line._retry : line._open)]
            : [CreatePeerForElement(line._face)];
    }
}
