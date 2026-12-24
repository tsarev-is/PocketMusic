using Avalonia.Controls;

namespace PocketMusic.DesignSystem;

/// <summary>
/// Tells the layouts of a computer from that of a phone: a phone keeps its one column in any position.
/// </summary>
internal static class WideLayout
{
    /// <summary>
    /// The width of a page from which a picture stands beside its text and the rows of tracks have a column of albums.
    /// </summary>
    internal const double PageFrom = 640;

    /// <summary>
    /// The widest a page of settings or a search field gets: a line longer than this is hard to follow.
    /// </summary>
    internal const double ReadingWidth = 760;

    /// <summary>
    /// Whether a page of this width is laid out for a computer.
    /// </summary>
    /// <param name="width">
    /// The width the page gets.
    /// </param>
    /// <returns>
    /// <see langword="false" /> on a phone and in a narrow window.
    /// </returns>
    internal static bool IsPage(double width) => !HostFeatures.Current.IsPhone && width >= PageFrom;

    /// <summary>
    /// Keeps a control from growing wider than it is of use, at the left edge like the titles above it.
    /// </summary>
    /// <param name="control">
    /// The control.
    /// </param>
    /// <param name="width">
    /// The widest it gets on a computer.
    /// </param>
    /// <returns>
    /// The control itself on a phone, or what holds it.
    /// </returns>
    internal static Control Limit(Control control, double width = ReadingWidth) => HostFeatures.Current.IsPhone ? control : new Grid
    {
        ColumnDefinitions = { new ColumnDefinition(1, GridUnitType.Star) { MaxWidth = width } },
        Children = { control },
    };

    /// <summary>
    /// Keeps the parts of a page of settings on a computer in one column in the middle.
    /// </summary>
    /// <param name="control">
    /// A part of the page as wide as the page.
    /// </param>
    /// <param name="around">
    /// The space left and right that is not of the part itself.
    /// </param>
    /// <returns>
    /// The part.
    /// </returns>
    internal static T Center<T>(T control, double around = 0)
        where T : Control
    {
        if (!HostFeatures.Current.IsPhone)
            control.MaxWidth = ReadingWidth - around - control.Margin.Left - control.Margin.Right;
        return control;
    }
}
