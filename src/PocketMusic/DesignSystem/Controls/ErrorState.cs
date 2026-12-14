using System.Windows.Input;
using Avalonia.Controls;
using PocketMusic.Resources;

namespace PocketMusic.DesignSystem.Controls;

/// <summary>
/// Presents an error, expandable details and an optional retry command.
/// </summary>
public sealed class ErrorState : EmptyState
{
    /// <summary>
    /// Creates an error view with expandable technical details and optional recovery actions.
    /// </summary>
    public ErrorState(string title, string explanation, string details, ICommand? retryCommand = null,
        string? remedyLabel = null, ICommand? remedy = null)
        : base(Icons.Error, title, explanation, remedyLabel, remedy)
    {
        if (retryCommand != null) Children.Add(new Button { Content = Strings.Retry, Command = retryCommand });
        if (string.IsNullOrEmpty(details)) return;
        var technical = new TextBlock { Text = details, TextWrapping = Avalonia.Media.TextWrapping.Wrap, IsVisible = false };
        Children.Add(Ui.Button(Strings.Details, () => technical.IsVisible = !technical.IsVisible));
        Children.Add(technical);
    }
}
