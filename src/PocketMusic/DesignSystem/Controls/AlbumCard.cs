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
        if (TrackBadges.IsNew(addedAt, clock.GetUtcNow()))
        {
            var dot = new Border
            {
                Width = 8,
                Height = 8,
                CornerRadius = new(4),
                Margin = new(8),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top
            };
            dot.Role(Border.BackgroundProperty, "Accent");
            art.Children.Add(dot);
            AutomationProperties.SetName(this, string.Format(Strings.NewAlbum, title));
        }
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        var labels = new StackPanel { Children = { Ui.Text(title), Ui.Text(subtitle, "Subhead") } };
        layout.Children.AddRange([art, labels]);
        Content = layout;
        SetWide(false);
    }

    internal void AddBadge(string text) => ((StackPanel)layout.Children[1]).Children.Add(SourceBadge(text));

    internal static Control SourceBadge(string text)
    {
        var badge = new Border
        {
            Child = Ui.Text(text, "Caption"),
            HorizontalAlignment = HorizontalAlignment.Left,
            CornerRadius = new(4),
            Padding = new(6, 1),
        };
        badge.Role(Border.BackgroundProperty, "Surface2");
        AutomationProperties.SetAccessibilityView(badge, AccessibilityView.Raw);
        return badge;
    }

    internal void UseLargeTypeRow()
    {
        SetWide(true);
        HorizontalAlignment = HorizontalAlignment.Stretch;
        Cover.Width = Cover.Height = 64;
        layout.Children[0].VerticalAlignment = VerticalAlignment.Center;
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
        SizeChanged += (_, e) => Cover.Width = Cover.Height = e.NewSize.Width;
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
        layout.Children[1].VerticalAlignment = wide ? VerticalAlignment.Center : VerticalAlignment.Top;
        // Under the cover the text keeps off the edges of the plate, and its rounded corners do not clip the last line.
        layout.Children[1].Margin = wide ? default : new Avalonia.Thickness(10, 0, 10, 10);
    }
}
