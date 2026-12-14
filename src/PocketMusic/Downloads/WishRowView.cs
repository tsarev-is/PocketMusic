using System.ComponentModel;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using PocketMusic.DesignSystem;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Discography;

namespace PocketMusic.Downloads;

/// <summary>
/// One row of «Хочу скачать»: it shows one wish after another, see <see cref="ReboundRows{TItem,TRow}"/>.
/// </summary>
internal sealed class WishRowView : Border, IRecycledRow
{
    private readonly TextBlock _title = Ui.Text("", "Headline", 2);
    private readonly TextBlock _subtitle = Ui.Text("", "Subhead");
    private readonly TextBlock _status = Ui.Text("", "Caption", 2);
    private readonly Artwork _cover = new(48, 8) { VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _find;
    private readonly Button _more;
    private readonly ItemRow _line;
    private WishRow? _row;

    /// <summary>
    /// Creates an empty row.
    /// </summary>
    /// <param name="find">
    /// Searches copies of the wish.
    /// </param>
    /// <param name="menu">
    /// Opens the menu of the wish.
    /// </param>
    internal WishRowView(Action<WishRow> find, Action<WishRow> menu)
    {
        foreach (var text in new[] { _subtitle, _status })
            text.Role(TextBlock.ForegroundProperty, "Text.Secondary");
        var description = new Grid { ColumnDefinitions = new("Auto,*"), ColumnSpacing = 12, IsHitTestVisible = false, Margin = new Thickness(16, 8, 0, 0) };
        description.Place(_cover, 0);
        description.Place(new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { _title, _subtitle, _status } }, 1);
        _find = Ui.Button(DiscographyText.FindCopies, () => Act(find), "chip");
        _find.Margin = new Thickness(76, 0, 0, 0);
        _more = Ui.IconButton(Icons.MoreVert, "", () => Act(menu));
        _line = new ItemRow("", () => Act(menu), description, _more, _find) { MinHeight = 64 };
        _line.Surface.MenuRequested += () => Act(menu);
        Child = _line;

        void Act(Action<WishRow> action)
        {
            if (_row is { } row) action(row);
        }
    }

    /// <summary>
    /// Shows a wish.
    /// </summary>
    /// <param name="row">
    /// The wish, or <see langword="null"/> while the row waits.
    /// </param>
    internal void Show(WishRow? row)
    {
        if (_row is not null) _row.PropertyChanged -= OnChanged;
        _row = row;
        AutomationProperties.SetAutomationId(_line, row is null ? null : "Wished." + row.Item.Id);
        AutomationProperties.SetAutomationId(_more, row is null ? null : "WishedMenu." + row.Item.Id);
        if (row is null) return;
        row.PropertyChanged += OnChanged;
        Update(row);
    }

    /// <inheritdoc />
    void IRecycledRow.Park() => Show(null);

    /// <inheritdoc />
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        if (_row is not null) _row.PropertyChanged -= OnChanged;
    }

    /// <inheritdoc />
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Show(_row);
    }

    private void OnChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_row is { } row) Update(row);
    }

    private void Update(WishRow row)
    {
        _title.Text = row.Title;
        _subtitle.Text = row.Subtitle;
        _status.Text = row.Status;
        _cover.Fallback = DownloadsView.Fallback(row.Item);
        _find.IsEnabled = !row.IsFinding;
        var name = row.Title + " · " + row.Subtitle + " · " + row.Status;
        AutomationProperties.SetName(_line, name);
        AutomationProperties.SetName(_line.Surface, name);
        AutomationProperties.SetName(_more, row.Title + ": " + PocketMusic.Search.OnlineSearchTexts.Actions);
    }
}
