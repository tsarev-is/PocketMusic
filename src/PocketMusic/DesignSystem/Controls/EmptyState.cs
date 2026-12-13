using System.Windows.Input;
using Avalonia.Automation;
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
        Children.Add(icon);
        if (!string.IsNullOrEmpty(title)) Children.Add(Ui.Text(title, "Headline", 2));
        if (!string.IsNullOrEmpty(explanation)) Children.Add(Ui.Text(explanation, "Body", 3));
        if (command != null && actionLabel != null)
        {
            AddAction(actionLabel, command, "primary");
        }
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
