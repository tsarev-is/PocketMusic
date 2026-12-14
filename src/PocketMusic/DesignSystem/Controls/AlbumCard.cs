using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using PocketMusic.Core.Presentation;
using PocketMusic.Resources;

namespace PocketMusic.DesignSystem.Controls;

/// <summary>
/// Shows an album cover, metadata and a recency marker based on the library addition date.
/// </summary>
public sealed class AlbumCard : MediaCard
{
    private readonly Grid layout = new();
    private readonly TextBlock titleLabel = Ui.Text("");
    private readonly TextBlock subtitleLabel = Ui.Text("", "Subhead");
    private Border? newDot;
    private bool? isWide;

    /// <summary>
    /// Gets the artwork slot used in both shelf layouts.
    /// </summary>
    public Artwork Cover { get; } = new(ArtworkSize.AlbumCard);

    /// <summary>
    /// Creates an album card and determines recency from the supplied clock.
    /// </summary>
    public AlbumCard(string title, string subtitle, DateTimeOffset addedAt, TimeProvider clock) : base(title)
    {
        var art = new Grid { Children = { Cover } };
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        var labels = new StackPanel { Children = { titleLabel, subtitleLabel } };
        SetText(title, subtitle);
        layout.Children.AddRange([art, labels]);
        Content = layout;
        SetWide(false);
        MarkNew(title, addedAt, clock);
    }

    /// <summary>
    /// Shows another album in the card of a list.
    /// </summary>
    internal void Show(string title, string subtitle, DateTimeOffset addedAt, TimeProvider clock)
    {
        AutomationProperties.SetName(this, title);
        SetText(title, subtitle);
        MarkNew(title, addedAt, clock);
    }

    // The dot of an album added lately.
    private void MarkNew(string title, DateTimeOffset addedAt, TimeProvider clock)
    {
        var isNew = TrackBadges.IsNew(addedAt, clock.GetUtcNow());
        if (isNew && newDot is null)
        {
            newDot = new Border
            {
                Width = 8,
                Height = 8,
                CornerRadius = new(4),
                Margin = new(8),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top
            };
            newDot.Role(Border.BackgroundProperty, "Accent");
            AddOverlay(newDot);
        }

        newDot?.IsVisible = isNew;
        if (isNew) AutomationProperties.SetName(this, string.Format(Strings.NewAlbum, title));
    }

    /// <summary>
    /// Puts another picture in the place of the cover: the mosaic of a playlist, the photo of an artist.
    /// </summary>
    internal void SetPicture(Control picture) => ((Grid)layout.Children[0]).Children[0] = picture;

    internal void SetText(string title, string subtitle)
    {
        titleLabel.Text = title;
        subtitleLabel.Text = subtitle;
        subtitleLabel.IsVisible = !string.IsNullOrWhiteSpace(subtitle);
    }

    internal void AddBadge(string text) => AddLine(Ui.Badge(text));

    /// <summary>
    /// Puts a line of a page under the labels: the state of a download, a choice, the sources of the release.
    /// </summary>
    internal void AddLine(Control line) => ((StackPanel)layout.Children[1]).Children.Add(line);

    /// <summary>
    /// Puts a sign of a page over the cover: the ring of a download.
    /// </summary>
    internal void AddOverlay(Control sign) => ((Grid)layout.Children[0]).Children.Add(sign);

    internal Control WithMenu(Action show)
    {
        MenuRequested += show;
        var more = Ui.PictureButton(Icons.MoreVert, Texts.ShellTexts.More, show);
        more.HorizontalAlignment = HorizontalAlignment.Right;
        more.VerticalAlignment = VerticalAlignment.Top;
        var cell = new Grid { Margin = Margin, Children = { this, more } };
        Margin = default;
        return cell;
    }

    internal void UseLargeTypeRow()
    {
        SetWide(true);
        HorizontalAlignment = HorizontalAlignment.Stretch;
        Cover.Width = Cover.Height = 64;
        layout.Children[0].VerticalAlignment = VerticalAlignment.Center;
        WrapLabels();
    }

    internal void WrapLabels()
    {
        foreach (var label in ((StackPanel)layout.Children[1]).Children.OfType<TextBlock>())
        {
            label.TextWrapping = TextWrapping.Wrap;
            label.TextTrimming = TextTrimming.None;
            label.MaxLines = 0;
        }
    }

    internal void FillGridCell()
    {
        layout.Width = double.NaN;
        HorizontalAlignment = HorizontalAlignment.Stretch;
        Cover.FillWidth();
    }

    internal void SetWide(bool wide)
    {
        if (isWide == wide) return;
        isWide = wide;
        layout.Width = wide ? double.NaN : 144;
        layout.ColumnDefinitions = new ColumnDefinitions(wide ? "Auto,*" : "*");
        layout.RowDefinitions = new RowDefinitions(wide ? "Auto" : "Auto,Auto");
        layout.ColumnSpacing = 12;
        layout.RowSpacing = 4;
        Grid.SetColumn(layout.Children[1], wide ? 1 : 0);
        Grid.SetRow(layout.Children[1], wide ? 0 : 1);
        // A shelf stretches its cards to the tallest one: the covers stay in one line also when a card has no second line of text.
        VerticalContentAlignment = wide ? VerticalAlignment.Center : VerticalAlignment.Top;
        layout.Children[1].VerticalAlignment = wide ? VerticalAlignment.Center : VerticalAlignment.Top;
        // Under the cover the text keeps off the edges of the plate, and its rounded corners do not clip the last line.
        layout.Children[1].Margin = wide ? default : new Avalonia.Thickness(10, 0, 10, 10);
    }
}
