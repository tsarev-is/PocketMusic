using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using PocketMusic.Core.Presentation.Color;
using PocketMusic.Core.Recommendations.Recaps;
using PocketMusic.DesignSystem.Controls;

namespace PocketMusic.Stats;

/// <summary>
/// Draws a card as a picture of 1080×1920 on the phone. The picture looks the same whatever the theme and the font size of the phone are, so
/// its sizes stand here and not in the styles.
/// </summary>
internal static class RecapCardRenderer
{
    internal static readonly PixelSize Size = new(1080, 1920);

    // The card is laid out as a page of 360×640 and drawn three times as large.
    private const double Scale = 3;
    private const double Margin = 28;

    // A page that stands in no window takes no font from the theme: the app's own one is named here.
    private static readonly FontFamily Font = new("fonts:Inter#Inter, $Default");

    /// <summary>
    /// Draws a card. Runs on the UI thread.
    /// </summary>
    /// <param name="card">
    /// The card.
    /// </param>
    /// <param name="title">
    /// The name of the recap.
    /// </param>
    /// <param name="background">
    /// The color behind it.
    /// </param>
    /// <returns>
    /// The PNG.
    /// </returns>
    internal static byte[] Render(RecapCard card, string title, Rgb background)
    {
        using var bitmap = new RenderTargetBitmap(Size, new Vector(96 * Scale, 96 * Scale));
        var page = Page(card, title, background);
        var area = new Size(Size.Width / Scale, Size.Height / Scale);
        page.Measure(area);
        page.Arrange(new Rect(area));
        bitmap.Render(page);
        using var png = new MemoryStream();
        bitmap.Save(png, PngBitmapEncoderOptions.Default);
        return png.ToArray();
    }

    /// <summary>
    /// The page that is drawn.
    /// </summary>
    internal static Border Page(RecapCard card, string title, Rgb background)
    {
        var content = new StackPanel { Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        content.Children.Add(Text(card.Title, 22, FontWeight.SemiBold, 3));
        if (card.Number is { } number)
        {
            content.Children.Add(Text(number, number.Length > 8 ? 44 : 64, FontWeight.Bold, 2));
        }

        if (card.Caption is { } caption)
        {
            content.Children.Add(Text(caption, 24, FontWeight.SemiBold, 2));
        }

        if (card.Note is { } note)
        {
            content.Children.Add(Text(note, 17, FontWeight.Normal, 3));
        }

        var bars = card.Rows.Any(r => r.Share is not null);
        var rows = new StackPanel { Spacing = bars ? 8 : 14, Margin = new Thickness(0, 12, 0, 0) };
        foreach (var row in card.Rows.Take(bars ? card.Rows.Count : RecapBuilder.TopSize))
        {
            rows.Children.Add(row.Share is { } share ? Bar(row, share) : Row(row));
        }

        content.Children.Add(rows);
        var page = new Grid { RowDefinitions = new("Auto,*,Auto"), Margin = new Thickness(Margin, 40) };
        page.Place(Text(title, 30, FontWeight.Bold, 2), 0);
        page.Place(content, 0, 1);
        page.Place(Text("Pocket Music", 15, FontWeight.SemiBold, 1), 0, 2);
        return new Border { Background = Brush(background), Child = page };
    }

    private static Grid Row(RecapRow row)
    {
        var line = new Grid { ColumnDefinitions = new("28,*") };
        if (row.Rank is { } rank)
        {
            line.Place(Text(rank.ToString(System.Globalization.CultureInfo.InvariantCulture), 20, FontWeight.Bold, 1), 0);
        }

        var labels = new StackPanel { Children = { Text(row.Title, 20, FontWeight.SemiBold, 2) } };
        if (row.Detail is { } detail)
        {
            labels.Children.Add(Text(detail, 15, FontWeight.Normal, 2));
        }

        line.Place(labels, row.Rank is null ? 0 : 1);
        if (row.Rank is null)
        {
            Grid.SetColumnSpan(labels, 2);
        }

        return line;
    }

    private static StackPanel Bar(RecapRow row, double share)
    {
        var width = Size.Width / Scale - 2 * Margin;
        var line = new Grid { ColumnDefinitions = new("*,Auto") };
        line.Place(Text(row.Title, 14, FontWeight.SemiBold, 1), 0);
        line.Place(Text(row.Detail ?? string.Empty, 14, FontWeight.Normal, 1), 1);
        return new StackPanel
        {
            Spacing = 2,
            Children = { line, new Rectangle { Width = Math.Max(2, width * share), Height = 6, RadiusX = 3, RadiusY = 3, Fill = Brush(CardColor.Text), HorizontalAlignment = HorizontalAlignment.Left } },
        };
    }

    private static TextBlock Text(string text, double size, FontWeight weight, int lines) => new()
    {
        Text = text, FontFamily = Font, FontSize = size, FontWeight = weight, Foreground = Brush(CardColor.Text), TextWrapping = lines > 1 ? TextWrapping.Wrap : TextWrapping.NoWrap, MaxLines = lines,
        TextTrimming = TextTrimming.CharacterEllipsis,
    };

    internal static SolidColorBrush Brush(Rgb color) => new(Color.FromUInt32(0xff000000 | color.Packed));
}
