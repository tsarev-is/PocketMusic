using System.Windows.Input;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;

namespace PocketMusic.DesignSystem.Controls;

/// <summary>
/// Displays an empty collection explanation and an optional recovery action.
/// </summary>
public class EmptyState : StackPanel
{
    /// <summary>
    /// Creates an empty-state view with an optional command.
    /// </summary>
    public EmptyState(string glyph, string title, string explanation, string? actionLabel = null, ICommand? command = null)
    {
        Spacing = 8;
        var icon = new Border
        {
            Width = 64,
            Height = 64,
            CornerRadius = new(32),
            HorizontalAlignment = HorizontalAlignment.Center,
            Child = new PmIcon { Text = glyph, FontSize = 48 }
        };
        icon.Role(Border.BackgroundProperty, "Surface2");
        Children.Add(icon);
        if (!string.IsNullOrEmpty(title)) AddText(Ui.Text(title, "Headline", 2));
        if (!string.IsNullOrEmpty(explanation)) AddText(Ui.Paragraph(explanation));
        if (command != null && actionLabel != null)
        {
            AddAction(actionLabel, command, "primary");
        }
    }

    // The sign, the texts and the buttons stand on one axis, also when a text takes several lines. The explanation is never cut: at a
    // large font three lines hold only its beginning.
    private void AddText(TextBlock label)
    {
        label.TextAlignment = TextAlignment.Center;
        Children.Add(label);
    }

    /// <summary>
    /// Places the state on a page that does not scroll by itself: with a large font in a low window its button is reached by scrolling.
    /// </summary>
    /// <returns>
    /// The scroller, shown and hidden with the state. A state inside a list or a page that scrolls needs none.
    /// </returns>
    internal ScrollViewer InPage()
    {
        var page = new ScrollViewer { Content = this, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        page.Bind(IsVisibleProperty, this.GetObservable(IsVisibleProperty));
        return page;
    }

    internal Button AddAction(string label, ICommand command, string style = "secondary")
    {
        var action = new Button { Content = label, Command = command, HorizontalAlignment = HorizontalAlignment.Center };
        action.Classes.Add(style);
        AutomationProperties.SetName(action, label);
        Children.Add(action);
        return action;
    }
}
