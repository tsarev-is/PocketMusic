using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using PocketMusic.DesignSystem.Controls;

namespace PocketMusic.Shell;

/// <summary>
/// The header of a tab page: a left-aligned <c>title1</c> 16 dp under the status bar, optional actions at the right edge
/// («⋮» or the settings), and under it the slot where the shell shows the scan and import strips of the current screen.
/// </summary>
public sealed class RootHeader : StackPanel
{
    /// <summary>
    /// Creates the header.
    /// </summary>
    /// <param name="title">
    /// The title of the tab.
    /// </param>
    /// <param name="titleName">
    /// The name of the title element.
    /// </param>
    /// <param name="action">
    /// The actions at the right edge, if any.
    /// </param>
    /// <param name="back">
    /// Optional back button for a page pushed on the tab stack.
    /// </param>
    /// <param name="subtitle">
    /// Optional detail displayed below the title.
    /// </param>
    public RootHeader(string title, string titleName, Control? action = null, Button? back = null, TextBlock? subtitle = null)
    {
        Name = "RootHeaderBar";
        Title = Ui.Text(title, "Title1");
        Title.Name = titleName;
        Title.VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetHeadingLevel(Title, 1);

        // A 48 dp row with the title centred: the first line of the title starts 16 dp under the status bar.
        var row = new Grid
        {
            ColumnDefinitions = new("Auto,*,Auto"), MinHeight = 48,
            Margin = new Thickness(back is null ? 16 : 4, 8, 4, 0),
        };
        if (back is not null)
        {
            back.VerticalAlignment = VerticalAlignment.Center;
            row.Place(back, 0);
        }
        row.Place(subtitle is null ? Title : new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center, Spacing = 2, Children = { Title, subtitle },
        }, 1);
        if (action is not null)
        {
            action.VerticalAlignment = VerticalAlignment.Center;
            row.Place(action, 2);
        }

        Children.Add(row);
        // The row is taller than a title of one line: the strip of a root takes the empty space under it. A page with a way back has no
        // strip and needs a gap of its own.
        StatusSlot.Margin = back is null ? new Thickness(0, -7, 0, 0) : new Thickness(0, 0, 0, 8);
        Children.Add(StatusSlot);
    }

    /// <summary>
    /// Gets the title.
    /// </summary>
    public TextBlock Title { get; }

    /// <summary>
    /// Gets the slot for the shell's status strips. Library health places it in the footer.
    /// </summary>
    public Panel StatusSlot { get; } = new Grid { Name = "RootStatusSlot" };
}
