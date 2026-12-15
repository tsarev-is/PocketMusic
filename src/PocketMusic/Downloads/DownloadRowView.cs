using System.ComponentModel;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using PocketMusic.Core.Acquisition;
using PocketMusic.DesignSystem;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Resources;
using PocketMusic.Shell;
using Avalonia.VisualTree;

namespace PocketMusic.Downloads;

/// <summary>
/// One row of «Загрузки»: it shows one download after another, see <see cref="ReboundRows{TItem,TRow}"/>.
/// </summary>
public sealed class DownloadRowView : Border, IRecycledRow
{
    private readonly ItemSurface _surface;
    private readonly Artwork _cover = new() { FadesReplacement = false };
    private readonly TextBlock _title = Ui.Text("", "Body");
    private readonly TextBlock _source = Ui.Text("", "Caption");
    private readonly TextBlock _status = Ui.Text("", "Caption", 2);
    private readonly TextBlock _percent = Ui.Text("", "Caption");
    private readonly ProgressBar _progress = new() { Minimum = 0, Maximum = 1, Height = 4, MinHeight = 4 };
    private readonly TextBlock _transfer = Ui.Text("", "Caption");
    private readonly PmIcon _chevron = new();
    private readonly Border _open = new() { MinHeight = 48, IsHitTestVisible = false };
    private readonly WrapPanel _actions = new() { Orientation = Orientation.Horizontal };
    private DownloadAction[] _shown = [];
    private DownloadRowModel? _row;
    private DownloadRowModel? _watched;
    private bool? _error;
    private IDisposable? _statusColor;

    /// <summary>
    /// Creates a row of one download.
    /// </summary>
    /// <param name="row">
    /// The row model.
    /// </param>
    public DownloadRowView(DownloadRowModel row)
        : this() => Show(row);

    /// <summary>
    /// Creates an empty row.
    /// </summary>
    internal DownloadRowView()
    {
        _source.Role(TextBlock.ForegroundProperty, "Text.Secondary");
        _transfer.Role(TextBlock.ForegroundProperty, "Text.Secondary");
        _percent.Role(TextBlock.ForegroundProperty, "Text.Secondary");
        AutomationProperties.SetAccessibilityView(_chevron, AccessibilityView.Raw);
        AutomationProperties.SetAccessibilityView(_cover, AccessibilityView.Raw);
        var statusLine = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
        statusLine.Place(_status, 0);
        statusLine.Place(_percent, 1);
        var texts = new StackPanel { Spacing = 2, Children = { _title, _source, statusLine, _progress, _transfer } };
        var layout = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), RowDefinitions = new("Auto,Auto"), ColumnSpacing = 12 };
        layout.Place(_cover, 0);
        layout.Place(texts, 1);
        layout.Place(_chevron, 2);
        var openLabel = Ui.Text(DownloadRowModel.LabelOf(DownloadAction.Open));
        openLabel.Role(TextBlock.ForegroundProperty, "Accent");
        _open.Child = openLabel;
        AutomationProperties.SetAccessibilityView(_open, AccessibilityView.Raw);
        layout.Place(_open, 1, 1);
        Grid.SetColumnSpan(_open, 2);
        layout.Margin = new Thickness(16, 4, 8, 4);
        layout.MinHeight = 56;
        _actions.Margin = new Thickness(16 + _cover.Width + layout.ColumnSpacing, 0, 8, 4);
        var line = new ItemRow("", () =>
        {
            if (_row is { } row) _ = row.Owner.TouchAsync(row);
        }, layout, footer: _actions);
        _surface = line.Surface;
        Child = line;
    }

    /// <summary>
    /// Shows a download.
    /// </summary>
    /// <param name="row">
    /// The download, or <see langword="null"/> while the row waits.
    /// </param>
    internal void Show(DownloadRowModel? row)
    {
        if (_row != row)
        {
            // The cover is given back first: its picture may be released at once.
            Watch(null);
            _row = row;
            Mark(this, "DownloadRow.");
            Mark(_surface, "DownloadRowSurface.");
            Mark(_cover, "DownloadCover.");
            Mark(_transfer, "DownloadTransfer.");
            Mark(_open, "DownloadAction.Open.");
        }

        if (row is null)
        {
            ShowActions([]);
            return;
        }

        if (this.IsAttachedToVisualTree()) Watch(row);
        Update(row);
    }

    /// <inheritdoc />
    void IRecycledRow.Park() => Show(null);

    /// <inheritdoc />
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (_row is not { } row) return;
        Watch(row);
        Update(row);
    }

    /// <inheritdoc />
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        Watch(null);
    }

    private void Mark(Control part, string name) => AutomationProperties.SetAutomationId(part, _row is { } row ? name + row.Id : null);

    private void Watch(DownloadRowModel? row)
    {
        if (_watched == row) return;
        if (_watched is { } before)
        {
            _watched = null;
            before.PropertyChanged -= OnChanged;
            _cover.Source = null;
            ((IObservedRow)before).Detach();
        }

        if (row is null) return;
        _watched = row;
        row.PropertyChanged += OnChanged;
        ((IObservedRow)row).Attach();
    }

    private void OnChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_row is { } row) Update(row);
    }

    private void ActionPressedChanged(object? sender, AvaloniaPropertyChangedEventArgs args)
    {
        if (args.Property == Button.IsPressedProperty)
            _surface.SetActionPressed(_actions.Children.OfType<Button>().Any(button => button.IsPressed));
    }

    private void Update(DownloadRowModel row)
    {
        Margin = new Thickness(row.Depth * 24, 0, 0, 0);
        _cover.Placeholder.Text = row.Job.Kind switch
        {
            DownloadKind.Track => Icons.MusicNote,
            _ => Icons.Album,
        };
        // The cover of the album once the library has it; the glyph until then.
        _cover.Source = row.Cover;
        _title.Text = row.Title;
        _source.Text = row.SourceLine;
        _source.IsVisible = row.SourceLine.Length > 0;
        _status.Text = row.Status;
        if (_error != row.IsError)
        {
            _error = row.IsError;
            _statusColor?.Dispose();
            _statusColor = _status.Bind(TextBlock.ForegroundProperty,
                _status.GetResourceObservable(row.IsError ? "State.Error" : "Text.Secondary"));
        }

        _percent.Text = row.Percent;
        _percent.IsVisible = row.Percent.Length > 0;
        // An unfinished download keeps the place of its bar: «Продолжить» or the start of the download does not make the row taller.
        _progress.IsVisible = row.ShowProgress || row.KeepsProgressPlace;
        _progress.Opacity = row.ShowProgress ? 1 : 0;
        _progress.IsIndeterminate = row.ShowProgress && row.IsIndeterminate;
        _progress.Value = row.Progress;
        _transfer.Text = row.Transfer;
        _transfer.IsVisible = row.IsDetailOpen && row.Transfer.Length > 0;
        _chevron.Text = row.IsExpanded ? Icons.ExpandLess : Icons.ExpandMore;
        _chevron.IsVisible = row.IsExpandable;
        // «Открыть» of a candidate that waits for review leads to «Нужна проверка»; the whole row opens it too.
        _open.IsVisible = row.Actions.Contains(DownloadAction.Open) || row.Actions.Contains(DownloadAction.OpenReview);
        AutomationProperties.SetName(_surface, _open.IsVisible
            ? row.AccessibleName + ". " + DownloadRowModel.LabelOf(DownloadAction.Open) : row.AccessibleName);
        AutomationProperties.SetItemStatus(_surface, !row.IsExpandable ? null
            : row.IsExpanded ? Strings.Downloads_Expanded : Strings.Downloads_Collapsed);
        ShowActions([.. row.Actions.Where(action => action is not (DownloadAction.Open or DownloadAction.OpenReview))]);
    }

    // The buttons stay too: the first one is always the filled one, so only their labels change.
    private void ShowActions(DownloadAction[] actions)
    {
        _shown = actions;
        while (_actions.Children.Count < actions.Length)
        {
            var place = _actions.Children.Count;
            var button = Ui.Button("", () =>
            {
                if (_row is { } row && place < _shown.Length) _ = row.Owner.ExecuteAsync(row, _shown[place]);
            }, place == 0 ? "secondary" : "text");
            button.PropertyChanged += ActionPressedChanged;
            button.MinHeight = 48;
            _actions.Children.Add(button);
        }

        for (var i = 0; i < _actions.Children.Count; i++)
        {
            var button = (Button)_actions.Children[i];
            button.IsVisible = i < actions.Length;
            if (i >= actions.Length || _row is not { } row)
            {
                AutomationProperties.SetAutomationId(button, null);
                continue;
            }

            var label = DownloadRowModel.LabelOf(actions[i]);
            button.Content = label;
            AutomationProperties.SetAutomationId(button, $"DownloadAction.{actions[i]}.{row.Id}");
            AutomationProperties.SetName(button, $"{label}: {row.Title}");
        }

        _actions.IsVisible = actions.Length > 0;
    }
}
