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
}
