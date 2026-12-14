using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;

namespace PocketMusic.DesignSystem.Controls;

/// <summary>
/// Arranges chips in a horizontally scrollable row.
/// </summary>
public sealed class ChipStrip : ScrollViewer
{
    protected override Type StyleKeyOverride => typeof(ScrollViewer);

    /// <summary>
    /// Creates a scrollable strip containing the supplied chips in order.
    /// </summary>
    public ChipStrip(IEnumerable<Control> chips)
    {
        HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden;
        VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        row.Children.AddRange(chips);
        Content = row;
    }

    /// <summary>
    /// Replaces the chips; the line stays scrolled to where the owner left it.
    /// </summary>
    internal void SetChips(IReadOnlyList<Control> chips) => ((StackPanel)Content!).SetChildren(chips);
}
