using System.Windows.Input;
using Avalonia.Controls;
using Avalonia.Layout;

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
        Children.AddRange([icon, Ui.Text(title, "Headline", 2), Ui.Text(explanation, "Body", 3)]);
        if (command != null && actionLabel != null)
        {
            var action = new Button { Content = actionLabel, Command = command };
            action.Classes.Add("primary");
            Children.Add(action);
        }
    }
}
