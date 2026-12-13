using System.Windows.Input;
using Avalonia.Controls;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Resources;

namespace PocketMusic.Views;

public partial class LibraryOverviewView : UserControl
{
    public LibraryOverviewView()
    {
        InitializeComponent();
        EmptyHost.Content = new EmptyState(Icons.LibraryMusic, Strings.LibraryEmptyTitle, Strings.LibraryEmptyText);
    }

    /// <summary>
    /// Gives the empty state its buttons: «Добавить файлы» as the main one and, when given, a second one beside it
    /// («Найти музыку на телефоне»).
    /// </summary>
    /// <param name="label">
    /// Text of the main button.
    /// </param>
    /// <param name="command">
    /// What the main button does.
    /// </param>
    /// <param name="secondLabel">
    /// Text of the second button.
    /// </param>
    /// <param name="secondCommand">
    /// What the second button does.
    /// </param>
    public void SetEmptyAction(string label, ICommand command, string? secondLabel = null, ICommand? secondCommand = null)
    {
        var empty = new EmptyState(Icons.LibraryMusic, Strings.LibraryEmptyTitle, Strings.LibraryEmptyText, label, command);
        if (secondLabel is not null && secondCommand is not null)
            empty.AddAction(secondLabel, secondCommand);

        EmptyHost.Content = empty;
    }
}
