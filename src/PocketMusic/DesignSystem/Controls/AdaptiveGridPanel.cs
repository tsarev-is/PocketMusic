using Avalonia;
using Avalonia.Controls.Primitives;

namespace PocketMusic.DesignSystem.Controls;

/// <summary>
/// Arranges equally sized cards and reflows them when width or font scale changes.
/// </summary>
public sealed class AdaptiveGridPanel : UniformGrid
{
    private static readonly StyledProperty<double> FontScaleProperty =
        AvaloniaProperty.Register<AdaptiveGridPanel, double>("FontScale", 1);

    /// <summary>
    /// Creates a grid bound to the current font scale.
    /// </summary>
    public AdaptiveGridPanel()
    {
        Columns = AdaptiveGrid.Columns(Bounds.Width, GetValue(FontScaleProperty));
        this.Role(FontScaleProperty, "Font.Scale");
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == BoundsProperty || change.Property == FontScaleProperty)
            SetCurrentValue(ColumnsProperty, AdaptiveGrid.Columns(Bounds.Width, GetValue(FontScaleProperty)));
    }
}
