using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;

namespace PocketMusic.DesignSystem.Controls;

/// <summary>
/// Arranges the primary action across the whole row, with optional independently focusable actions.
/// </summary>
internal sealed class ItemRow : Grid
{
    internal ItemSurface Surface { get; }

    internal ItemRow(string name, Action activate, Control face, Control? trailing = null, Control? footer = null, bool card = false)
    {
        ClipToBounds = true;
        MinHeight = 56;
        ColumnDefinitions = new("*,Auto");
        if (footer is not null) RowDefinitions = new("Auto,Auto");

        Surface = card ? new MediaCard(name) : new ItemSurface(name);
        Surface.SetArtworkScope(face);
        Surface.Click += (_, _) => activate();
        this.Place(Surface, 0);
        SetColumnSpan(Surface, 2);
        if (footer is not null) SetRowSpan(Surface, 2);

        face.IsHitTestVisible = false;
        AutomationProperties.SetAccessibilityView(face, AccessibilityView.Raw);
        this.Place(face, 0);
        if (trailing is null) SetColumnSpan(face, 2);
        else this.Place(trailing, 1);

        if (footer is not null)
        {
            this.Place(footer, 0, 1);
            SetColumnSpan(footer, 2);
        }
    }

    internal static Grid ArtworkAndLabels(Control artwork, string title, string subtitle, string? badge = null, bool wrapSubtitle = false)
    {
        var face = new Grid { ColumnDefinitions = new("Auto,*"), ColumnSpacing = 12, Margin = new Thickness(16, 4) };
        face.Place(artwork, 0);
        var labels = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Children = { Ui.Text(title, "Headline", 2), wrapSubtitle ? Ui.Paragraph(subtitle, "Subhead") : Ui.Text(subtitle, "Subhead", 2) },
        };
        // Without a second line the title stands against the middle of the picture.
        labels.Children[1].IsVisible = subtitle.Length > 0;
        if (badge is not null) labels.Children.Add(Ui.Badge(badge));
        face.Place(labels, 1);
        return face;
    }
}
