using Avalonia.Controls;
using Avalonia.Layout;

namespace PocketMusic.DesignSystem.Controls;

/// <summary>
/// Displays a compact cover and a two-line title for resuming playback.
/// </summary>
public sealed class ContinueTile : MediaCard
{
    /// <summary>
    /// Gets the artwork displayed beside the resume title.
    /// </summary>
    public Artwork Cover { get; } = new(56, 6) { FadesReplacement = false };

    /// <summary>
    /// Creates a resume tile with a two-line title.
    /// </summary>
    public ContinueTile(string title, bool wrap = false) : base(title)
    {
        MinHeight = 56;
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        var row = new Grid { ColumnDefinitions = new("Auto,*"), ColumnSpacing = 8 };
        row.Place(Cover, 0);
        row.Place(wrap ? Ui.Paragraph(title) : Ui.Text(title, "Body", 2), 1);
        Content = row;
        KeepPicture();
    }
}
